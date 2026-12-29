namespace NetPack.Tests;

using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using Xunit;

/// <summary>Everything is written to one folder, so names have to be unique, and with a
/// hash in it a name has to change along with the content.</summary>
public class OutputNameTests
{
    private const string Page = """<!doctype html><html><head><title>x</title></head><body><script src="./app/index.js"></script><script src="./admin/index.js"></script></body></html>""";

    private static BundleOptions Hashed(bool minify = false, SourceMapMode maps = SourceMapMode.None)
        => new() { EntryNames = "[name]-[hash]", Minify = minify, SourceMaps = maps };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Entries_with_the_same_name_do_not_replace_each_other(bool minify)
    {
        using var project = new TestProject(
            ("index.html", Page),
            ("app/index.js", "console.log('app');"),
            ("admin/index.js", "console.log('admin');"));
        var files = await project.Bundle("index.html", new BundleOptions { Minify = minify });
        var scripts = files.Where(m => m.Key.EndsWith(".js", StringComparison.Ordinal)).ToList();

        Assert.Equal(2, scripts.Count);
        Assert.Single(scripts, m => m.Value.Contains("\"app\""));
        Assert.Single(scripts, m => m.Value.Contains("\"admin\""));
        Assert.All(scripts, m => Assert.Contains($"./{m.Key}", files["index.html"]));
    }

    [Theory]
    [InlineData(false, SourceMapMode.None)]
    [InlineData(true, SourceMapMode.None)]
    [InlineData(true, SourceMapMode.Linked)]
    [InlineData(true, SourceMapMode.Inline)]
    [InlineData(true, SourceMapMode.External)]
    public async Task A_hash_covers_what_is_referenced(bool minify, SourceMapMode maps)
    {
        using var project = new TestProject(
            ("index.html", """<!doctype html><html><head><title>x</title></head><body><script src="./main.js"></script><script src="./other.js"></script></body></html>"""),
            ("main.js", "import('./lazy.js').then(m => console.log(m.text));"),
            ("lazy.js", "import('./deep.js'); export const text = 'lazy';"),
            ("deep.js", "export default 'deep 1';"),
            ("other.js", "console.log('other');"));
        var before = await project.Bundle("index.html", Hashed(minify, maps));
        var again = await project.Bundle("index.html", Hashed(minify, maps));
        project.Edit("deep.js", "export default 'deep 2';");
        var after = await project.Bundle("index.html", Hashed(minify, maps));

        Assert.Equal(before, again);

        string NameOf(System.Collections.Generic.IReadOnlyDictionary<string, string> files, string name)
            => files.Keys.Single(m => Regex.IsMatch(m, $@"^{name}-\w+\.js$"));

        // The names are part of who refers to them, all the way up to the page.
        foreach (var name in new[] { "deep", "lazy", "main" })
        {
            Assert.NotEqual(NameOf(before, name), NameOf(after, name));
        }

        Assert.Equal(NameOf(before, "other"), NameOf(after, "other"));

        foreach (var files in new[] { before, after })
        {
            Assert.Contains(NameOf(files, "main"), files["index.html"]);
            Assert.Contains(NameOf(files, "lazy"), files[NameOf(files, "main")]);
            Assert.Contains(NameOf(files, "deep"), files[NameOf(files, "lazy")]);

            foreach (var (name, content) in files.Where(m => m.Key.EndsWith(".js", StringComparison.Ordinal)))
            {
                Assert.DoesNotContain(content, c => c is >= '\uE000' and <= '\uF8FF'); // no placeholder is left
                Assert.Equal(maps is SourceMapMode.Linked or SourceMapMode.External, files.ContainsKey($"{name}.map"));

                if (maps == SourceMapMode.Linked)
                {
                    Assert.Contains($"sourceMappingURL={name}.map", content);
                }
            }
        }
    }

    [Fact]
    public async Task Hashed_chunks_can_refer_to_each_other()
    {
        using var project = new TestProject(
            ("main.js", "import('./a.js').then(a => a.next()).then(b => b.next()).then(a => console.log(a.name));"),
            ("a.js", "export const name = 'a'; export const next = () => import('./b.js');"),
            ("b.js", "export const name = 'b'; export const next = () => import('./a.js');"));
        var files = await project.Bundle("main.js", new BundleOptions { EntryNames = "[name]-[hash]", Minify = true, Platform = Platform.Node });
        var main = files.Keys.Single(m => m.StartsWith("main-", StringComparison.Ordinal));

        if (await project.Run($"import './{main}';") is { } printed)
        {
            Assert.Equal("a", printed);
        }
    }

    [Fact]
    public async Task Public_files_keep_their_place()
    {
        using var project = new TestProject(
            ("index.html", """<!doctype html><html><head><link rel="icon" href="/favicon.ico"></head><body><img src="/img/a.png"><script src="./main.js"></script></body></html>"""),
            ("main.js", "console.log('main');"),
            ("public/favicon.ico", "ICON"),
            ("public/img/a.png", "PNG"),
            ("public/data/deep/x.json", "{ }"),
            ("public/main.js", "never"));
        var files = await project.Bundle("index.html");

        Assert.Equal("ICON", files["favicon.ico"]);
        Assert.Equal("PNG", files["img/a.png"]);
        Assert.Equal("{ }", files["data/deep/x.json"]);
        Assert.Contains("\"main\"", files["main.js"]); // what is built wins
        Assert.Contains("/favicon.ico", files["index.html"]);
        Assert.Contains("/img/a.png", files["index.html"]);
    }
}
