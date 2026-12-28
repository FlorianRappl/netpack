namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Graph.Bundles;
using NetPack.Graph.Writers;
using NetPack.Syntax;
using Xunit;

/// <summary>
/// Pins the behavior that the caching and parallelism of the build pipeline must not
/// change: what gets resolved, that every module exists once, and what is written.
/// </summary>
public class BuildPipelineTests
{
    private static readonly OutputOptions Pretty = new() { IsOptimizing = false, IsReloading = false };
    private static readonly OutputOptions Minified = new() { IsOptimizing = true, IsReloading = false };

    private static JsBundle Primary(Traverse graph)
        => graph.Context.Bundles.Values.OfType<JsBundle>().First(b => b.IsPrimary);

    private static async Task InTempDir(Func<string, Task> run)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netpack-pipeline-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);

        try
        {
            await run(dir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task Write(string dir, string name, string content)
    {
        var path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
    }

    private static void AssertValid(string code)
    {
        var options = new ParserOptions { Tolerant = true, Jsx = false, TypeScript = false };
        Assert.Empty(Parser.ParseModule(code, "bundle.js", options).Diagnostics);
    }

    [Fact]
    public Task Nested_node_modules_win_over_the_hoisted_copy_per_importer() => InTempDir(async dir =>
    {
        // Same specifier, two answers: resolution results may only be shared between
        // importers that start their lookup at the same node_modules folder.
        await Write(dir, "package.json", "{}");
        await Write(dir, "src/main.js", "import a from 'a'; import dep from 'dep'; console.log(a, dep);");
        await Write(dir, "node_modules/a/package.json", """{ "name": "a", "version": "1.0.0", "main": "lib/deep/index.js" }""");
        await Write(dir, "node_modules/a/lib/deep/index.js", "import dep from 'dep'; export default ['a', dep];");
        await Write(dir, "node_modules/a/node_modules/dep/package.json", """{ "name": "dep", "version": "1.0.0", "main": "index.js" }""");
        await Write(dir, "node_modules/a/node_modules/dep/index.js", "export default 'nested-dep';");
        await Write(dir, "node_modules/dep/package.json", """{ "name": "dep", "version": "2.0.0", "main": "index.js" }""");
        await Write(dir, "node_modules/dep/index.js", "export default 'hoisted-dep';");

        using var graph = await Traverse.From(Path.Combine(dir, "src", "main.js"));
        var output = Primary(graph).Stringify(Pretty);

        Assert.Contains("nested-dep", output);
        Assert.Contains("hoisted-dep", output);
        Assert.Equal(3, graph.Context.Dependencies.Count);
    });

    [Fact]
    public Task A_browser_map_only_applies_within_its_own_package() => InTempDir(async dir =>
    {
        await Write(dir, "package.json", "{}");
        await Write(dir, "main.js", "import a from 'a'; import b from 'b'; console.log(a, b);");

        foreach (var (name, map) in new[] { ("a", """, "browser": { "./lib/impl.js": "./lib/web.js" }"""), ("b", "") })
        {
            await Write(dir, $"node_modules/{name}/package.json", $$"""{ "name": "{{name}}", "version": "1.0.0", "main": "lib/index.js"{{map}} }""");
            await Write(dir, $"node_modules/{name}/lib/index.js", "export { default } from './impl.js';");
            await Write(dir, $"node_modules/{name}/lib/impl.js", $"export default 'impl-{name}';");
            await Write(dir, $"node_modules/{name}/lib/web.js", $"export default 'web-{name}';");
        }

        using var graph = await Traverse.From(Path.Combine(dir, "main.js"));
        var output = Primary(graph).Stringify(Pretty);

        Assert.Contains("web-a", output);
        Assert.DoesNotContain("impl-a", output);
        Assert.Contains("impl-b", output);
        Assert.DoesNotContain("web-b", output);
    });

    [Fact]
    public Task A_file_created_after_its_directory_was_listed_is_found() => InTempDir(async dir =>
    {
        var listings = new DirectoryListingCache();
        await Write(dir, "package.json", "{}");
        await Write(dir, "main.js", "import './first';");
        await Write(dir, "first.js", "console.log('first');");

        using (await Traverse.From(Path.Combine(dir, "main.js"), [], [], directoryFiles: listings))
        {
        }

        await Write(dir, "main.js", "import './second';");
        await Write(dir, "second.js", "console.log('second');");

        using var graph = await Traverse.From(Path.Combine(dir, "main.js"), [], [], directoryFiles: listings);

        Assert.Contains("second", Primary(graph).Stringify(Pretty));
    });

    [Fact]
    public Task Concurrent_importers_share_one_module_and_one_external() => InTempDir(async dir =>
    {
        const int count = 300;
        var names = Enumerable.Range(0, count).Select(i => $"m{i}").ToArray();

        await Write(dir, "package.json", "{}");
        await Write(dir, "main.js", string.Join("\n", names.Select(n => $"import './{n}';")));
        await Write(dir, "leaf.js", "export default 'the-leaf';");

        foreach (var name in names)
        {
            await Write(dir, $"{name}.js", $"import leaf from './leaf'; import ext from 'ext'; console.log('{name}', leaf, ext);");
        }

        using var graph = await Traverse.From(Path.Combine(dir, "main.js"), ["ext"], []);
        var bundle = Primary(graph);
        var output = bundle.Stringify(Pretty);

        Assert.Equal(count + 3, bundle.Items.Length);
        Assert.Single(Regex.Matches(output, "the-leaf"));
        Assert.Single(Regex.Matches(output, "from \"ext\""));
    });

    [Fact]
    public Task Source_files_are_decoded_by_their_byte_order_mark() => InTempDir(async dir =>
    {
        await Write(dir, "package.json", "{}");
        await Write(dir, "main.js", "import a from './utf8'; import b from './utf16le'; import c from './utf16be'; console.log(a, b, c);");
        await File.WriteAllTextAsync(Path.Combine(dir, "utf8.js"), "export default 'ü-8';", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await File.WriteAllTextAsync(Path.Combine(dir, "utf16le.js"), "export default 'ü-16le';", Encoding.Unicode);
        await File.WriteAllTextAsync(Path.Combine(dir, "utf16be.js"), "export default 'ü-16be';", Encoding.BigEndianUnicode);

        using var graph = await Traverse.From(Path.Combine(dir, "main.js"));
        var output = Primary(graph).Stringify(Pretty);

        Assert.Contains("\"ü-8\"", output);
        Assert.Contains("\"ü-16le\"", output);
        Assert.Contains("\"ü-16be\"", output);
        Assert.DoesNotContain('\uFEFF', output);
        AssertValid(output);
    });

    [Fact]
    public Task A_bundle_wins_over_a_public_file_of_the_same_name() => InTempDir(async dir =>
    {
        var outDir = Path.Combine(dir, "dist");
        Directory.CreateDirectory(outDir);
        await Write(dir, "package.json", "{}");
        await Write(dir, "src/index.html", """<html><body><script type="module" src="./app.js"></script></body></html>""");
        await Write(dir, "src/app.js", "console.log('from-bundle');");
        await Write(dir, "src/public/app.js", "from-public");
        await Write(dir, "src/public/robots.txt", "robots");

        using var graph = await Traverse.From(Path.Combine(dir, "src", "index.html"));
        await new DiskResultWriter(graph.Context, outDir).WriteOut(Pretty);

        Assert.Contains("from-bundle", await File.ReadAllTextAsync(Path.Combine(outDir, "app.js")));
        Assert.Equal("robots", await File.ReadAllTextAsync(Path.Combine(outDir, "robots.txt")));
    });

    [Fact]
    public Task An_external_used_by_several_minified_bundles_is_mangled_per_bundle() => InTempDir(async dir =>
    {
        await Write(dir, "package.json", "{}");
        await Write(dir, "main.js", "import ext from 'ext'; console.log(ext); import('./lazy');");
        await Write(dir, "lazy.js", "import ext from 'ext'; export default ext;");

        using var graph = await Traverse.From(Path.Combine(dir, "main.js"), ["ext"], []);
        var bundles = graph.Context.Bundles.Values.OfType<JsBundle>().ToList();
        Assert.Equal(2, bundles.Count);

        foreach (var bundle in bundles)
        {
            // (<module>,<exports>,<require>)=>{<module>.exports=<require>.x(_hash)
            var wrapper = Regex.Match(bundle.Stringify(Minified), @"\((\w+),\w+,(\w+)\)=>\{(\w+)\.exports=(\w+)\.x\(_\w+\)");
            Assert.True(wrapper.Success);
            Assert.Equal(wrapper.Groups[1].Value, wrapper.Groups[3].Value);
            Assert.Equal(wrapper.Groups[2].Value, wrapper.Groups[4].Value);
        }
    });

    [Fact]
    public async Task Content_hash_covers_name_and_content()
    {
        const string content = "const ü = '日本';";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes($"/a/b.js:{content}"));

        Assert.StartsWith(await Hash.ComputeHash(stream), Hash.OfContent("/a/b.js", content));
        Assert.NotEqual(Hash.OfContent("/a/b.js", content), Hash.OfContent("/a/c.js", content));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16 * 1024)]
    [InlineData(100_000)]
    public async Task Content_hash_does_not_depend_on_how_the_content_is_split(int length)
    {
        // Four bytes each, which start at any position of the buffer because of the prefix.
        for (var prefix = 0; prefix < 5; prefix++)
        {
            var content = new string('x', prefix) + string.Concat(Enumerable.Repeat("😀", length / 4)) + "ü";
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes($"a:{content}"));
            var expected = Hash.OfContent("a", content);
            var middle = content.Length / 2;

            Assert.StartsWith(await Hash.ComputeHash(stream), expected);
            // Might be in the middle of a character.
            Assert.Equal(expected, Hash.OfContent("a", content[..middle], content[middle..]));
            Assert.Equal(expected, Hash.OfContent("a", content[..(middle / 2 + 1)], "", content[(middle / 2 + 1)..]));
        }
    }
}
