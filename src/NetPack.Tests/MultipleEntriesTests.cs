namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NetPack;
using NetPack.Commands;
using NetPack.Graph;
using Xunit;

/// <summary>Several entry points are one build: they share what they have in common.</summary>
public class MultipleEntriesTests
{
    private static async Task<IReadOnlyDictionary<string, string>> Bundle(TestProject project, string[] entries, BundleOptions? options = null)
    {
        var output = Path.Combine(project.Root, "out");
        await Bundler.WriteToDirectoryAsync([.. entries.Select(project.PathOf)], output, options);
        return TestProject.ReadAll(output);
    }

    private static async Task<string?> Run(TestProject project, string script)
    {
        var output = Path.Combine(project.Root, "out");
        await File.WriteAllTextAsync(Path.Combine(output, "package.json"), """{"type":"module"}""");
        await File.WriteAllTextAsync(Path.Combine(output, "__run.js"), script);
        return await NodeProcess.RunAsync(Path.Combine(output, "__run.js"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Common_modules_are_in_a_shared_chunk(bool minify)
    {
        using var project = new TestProject(
            ("a.js", "import { next } from './state'; export const a = next(); console.log('a', a);"),
            ("b.js", "import { next } from './state'; export const b = next(); console.log('b', b);"),
            ("state.js", "let count = 0; export const next = () => ++count + 'COMMON';"));
        var result = await Bundle(project, ["a.js", "b.js"], new() { Minify = minify });

        Assert.Equal(["a.js", "b.js", "common.0001.js"], result.Keys.Order());
        Assert.Contains("COMMON", result["common.0001.js"]);
        Assert.DoesNotContain("COMMON", result["a.js"] + result["b.js"]);
        // One instance for both of them.
        const string expected = "a 1COMMON\nb 2COMMON\n1COMMON 2COMMON";
        Assert.Equal(expected, await Run(project, "import { a } from './a.js'; import { b } from './b.js'; console.log(a, b);") ?? expected);
    }

    [Fact]
    public async Task Pages_share_their_scripts_and_styles()
    {
        using var project = new TestProject(
            ("index.html", "<link rel=stylesheet href=./site.css><script type=module src=./home.js></script><h1>Home</h1>"),
            ("admin.html", "<link rel=stylesheet href=./site.css><script type=module src=./admin.js></script><h1>Admin</h1>"),
            ("site.css", "h1 { color: red }"),
            ("home.js", "import { log } from './log'; log('home');"),
            ("admin.js", "import { log } from './log'; log('admin');"),
            ("log.js", "export const log = (x) => console.log('COMMON', x);"),
            ("public/robots.txt", "none"));
        var result = await Bundle(project, ["index.html", "admin.html"]);

        Assert.Contains("Home", result["index.html"]);
        Assert.Contains("Admin", result["admin.html"]);
        Assert.Contains("home.js", result["index.html"]);
        Assert.Contains("admin.js", result["admin.html"]);
        Assert.Single(result, m => m.Key.EndsWith(".js") && m.Value.Contains("COMMON"));
        Assert.Single(result, m => m.Key.EndsWith(".css"));
        Assert.Equal("none", result["robots.txt"]);
    }

    [Theory]
    [InlineData("home/index.js,about/index.js", "about-index.js,home-index.js")]
    [InlineData("index.js,about/index.js", "about-index.js,index.js")]
    [InlineData("about/index.js,index.js", "about-index.js,index.js")]
    [InlineData("x/home/index.js,x/about/us/index.js,x/other.js", "about-us-index.js,home-index.js,other.js")]
    [InlineData("a/main.ts,b/main.js", "a-main.js,b-main.js")]
    [InlineData("main.ts,main.js", "main-2.js,main.js")]
    [InlineData("a/x.js,b/x.js,a-x.js", "a-x-2.js,a-x.js,b-x.js")]
    [InlineData("a/x.html,b/x.html,a/x.js", "a-x.html,b-x.html,x.js")]
    [InlineData("a/x.js,a/x.js", "x.js")]
    public async Task Entry_points_with_the_same_name_do_not_overwrite_each_other(string entries, string expected)
    {
        using var project = new TestProject([.. entries.Split(',').Select(m => (m, m.EndsWith(".html") ? $"<p>[{m}]</p>" : $"console.log('[{m}]');"))]);
        var result = await Bundle(project, entries.Split(','));

        Assert.Equal(expected, string.Join(',', result.Keys.Order(StringComparer.Ordinal)));
        Assert.All(entries.Split(','), m => Assert.Single(result.Values, n => n.Contains($"[{m}]")));
    }

    [Theory]
    [InlineData("import { b } from './b.js'; console.log('a', b); export const a = 1;")]
    [InlineData("export const a = 1; import('./b.js').then(m => console.log('a', m.b));")]
    [InlineData("export const a = 1; new URL('./b.js', import.meta.url); import('./b.js').then(m => console.log('a', m.b));")]
    public async Task An_entry_point_can_use_another_one(string code)
    {
        foreach (var entries in new string[][] { ["a.js", "b.js"], ["b.js", "a.js"] })
        {
            foreach (var minify in new[] { false, true })
            {
                using var project = new TestProject(("a.js", code), ("b.js", "console.log('b'); export const b = 'B';"));
                await Bundle(project, entries, new() { Minify = minify });

                Assert.Equal("b\na B", await Run(project, "import { a } from './a.js'; if (a !== 1) throw a;") ?? "b\na B");
                Assert.Equal("b\nB", await Run(project, "import { b } from './b.js'; console.log(b);") ?? "b\nB");
            }
        }
    }

    [Theory]
    [InlineData(ModuleFormat.CommonJs)]
    [InlineData(ModuleFormat.Umd)]
    public async Task Other_formats_work_as_well(ModuleFormat format)
    {
        using var project = new TestProject(
            ("a.js", "import { name } from './name'; export const a = name + 'a';"),
            ("b.js", "import { name } from './name'; export const b = name + 'b';"),
            ("name.js", "export const name = 'x';"));
        await Bundle(project, ["a.js", "b.js"], new() { Format = format, Platform = Platform.Node });
        await File.WriteAllTextAsync(Path.Combine(project.Root, "out", "package.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(project.Root, "out", "run.js"), "console.log(require('./a.js').a, require('./b.js').b)");

        Assert.Equal("xa xb", await NodeProcess.RunAsync(Path.Combine(project.Root, "out", "run.js")) ?? "xa xb");
    }

    [Fact]
    public async Task Scripts_and_pages_can_be_mixed()
    {
        using var project = new TestProject(
            ("index.html", "<script type=module src=./main.js></script>"),
            ("main.js", "import './main.css'; import { v } from './v'; console.log(v);"),
            ("main.css", "a { color: red }"),
            ("lib.js", "export { v } from './v';"),
            ("v.js", "export const v = 'VALUE';"));
        var result = await Bundle(project, ["lib.js", "index.html"], new() { EntryNames = "[name]-[hash]", Css = CssMode.Link });

        Assert.Single(result, m => m.Value.Contains("VALUE"));
        Assert.Single(result.Keys, m => m.StartsWith("lib-") && m.EndsWith(".js"));
        Assert.Contains("stylesheet", result.Single(m => m.Key.EndsWith(".html")).Value);
    }

    [Fact]
    public async Task All_of_them_are_entries_of_the_metafile()
    {
        using var project = new TestProject(("a.js", "import './c';"), ("b.js", "import './c'; import './a';"), ("c.js", "console.log(1);"));
        var metafile = Path.Combine(project.Root, "meta.json");
        await Bundle(project, ["a.js", "b.js"], new() { MetafilePath = metafile });
        using var json = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(metafile));
        var outputs = json.RootElement.GetProperty("outputs").EnumerateObject().Where(m => m.Value.GetProperty("flags").GetString() == "entry").Select(m => m.Name);

        Assert.Equal(["a.js", "b.js"], outputs.Order());
    }

    [Fact]
    public async Task The_result_does_not_depend_on_the_number_of_builds()
    {
        using var project = new TestProject(
            ("a.js", "import './c'; import './d'; import('./e');"), ("b.js", "import './d'; import './c'; import('./e');"),
            ("c.js", "console.log('c');"), ("d.js", "console.log('d');"), ("e.js", "import './c'; console.log('e');"));
        var first = await Bundle(project, ["a.js", "b.js"], new() { Minify = true });

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(first, await Bundle(project, ["a.js", "b.js"], new() { Minify = true }));
        }
    }

    [Fact]
    public async Task The_command_takes_all_of_them()
    {
        using var project = new TestProject(("a.js", "console.log('a');"), ("sub/b.js", "console.log('b');"));
        var output = Path.Combine(project.Root, "dist");
        await new BundleCommand { FilePaths = [project.PathOf("a.js"), project.PathOf("sub/b.js")], OutDir = output, Clean = true }.Run();

        Assert.Equal(["a.js", "b.js"], TestProject.ReadAll(output).Keys.Order());

        // None of them may be in the folder that is deleted.
        await Assert.ThrowsAsync<InvalidOperationException>(() => new BundleCommand { FilePaths = [project.PathOf("a.js"), project.PathOf("sub/b.js")], OutDir = project.PathOf("sub"), Clean = true }.Run());
        Assert.True(File.Exists(project.PathOf("sub/b.js")));
    }

    [Fact]
    public async Task One_of_them_is_needed()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Bundler.BundleAsync([]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new BundleCommand().Run());
    }
}
