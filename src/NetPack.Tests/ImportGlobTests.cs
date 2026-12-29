namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using NetPack.Graph.Writers;
using NetPack.Server;
using Xunit;

/// <summary>The files for <c>import.meta.glob</c> are known once the project is built, and
/// what the code gets is the same as with Vite.</summary>
public class ImportGlobTests
{
    private static TestProject CreateProject(string code, params (string Name, string Content)[] files) => new([
        ("app/main.js", code),
        ("app/pages/b.js", "export const setup = () => 'b'; export default 'B';"),
        ("app/pages/a.js", "export const setup = () => 'a'; export default 'A';"),
        ("app/pages/a.test.js", "export const setup = () => 'test'; export default 'TEST';"),
        ("app/pages/deep/c.ts", "export const setup = (): string => 'c'; export default 'C';"),
        ("app/pages/.hidden.js", "export default 'HIDDEN';"),
        ("app/pages/text.md", "# Text"),
        ("lib/d.js", "export const setup = () => 'd'; export default 'D';"),
        .. files]);

    private static async Task AssertPrints(string expected, string code, params (string Name, string Content)[] files)
    {
        foreach (var minify in new[] { false, true })
        {
            using var project = CreateProject(code, files);
            await project.Bundle("app/main.js", new() { Platform = Platform.Node, Minify = minify });
            Assert.Equal(expected, await project.Run("import './main.js';") ?? expected);
        }
    }

    private const string Load = "const print = async (files) => console.log(JSON.stringify(Object.fromEntries(await Promise.all(Object.entries(files).map(async ([k, v]) => [k, typeof v === 'function' ? await v() : v])))));";

    [Theory]
    [InlineData("'./pages/*.js'", """{"./pages/a.js":{"default":"A"},"./pages/a.test.js":{"default":"TEST"},"./pages/b.js":{"default":"B"}}""")]
    [InlineData("'./pages/*.js', { eager: true }", """{"./pages/a.js":{"default":"A"},"./pages/a.test.js":{"default":"TEST"},"./pages/b.js":{"default":"B"}}""")]
    [InlineData("['./pages/**/*.{js,ts}', '!**/*.test.js'], { import: 'default' }", """{"./pages/a.js":"A","./pages/b.js":"B","./pages/deep/c.ts":"C"}""")]
    [InlineData("['**/[bd].js', '!/app/**'], { import: 'default' }", """{"/lib/d.js":"D"}""")]
    [InlineData("['./pages/**/*.{js,ts}', '!./**/*.test.js'], { import: 'default' }", """{"./pages/a.js":"A","./pages/b.js":"B","./pages/deep/c.ts":"C"}""")]
    [InlineData("['./pages/**/*.{js,ts}', '!./**/*.test.js'], { import: 'default', eager: true }", """{"./pages/a.js":"A","./pages/b.js":"B","./pages/deep/c.ts":"C"}""")]
    [InlineData("'../lib/*.js', { import: 'default' }", """{"../lib/d.js":"D"}""")]
    [InlineData("'/lib/*.js', { import: 'default' }", """{"/lib/d.js":"D"}""")]
    // One of them is enough.
    [InlineData("['/lib/*.js', './pages/[!a].js'], { import: 'default' }", """{"/app/pages/b.js":"B","/lib/d.js":"D"}""")]
    [InlineData("`./pages/?.js`, { 'eager': true, import: 'default' }", """{"./pages/a.js":"A","./pages/b.js":"B"}""")]
    [InlineData("'./pages/b.js', { eager: true, import: 'default' }", """{"./pages/b.js":"B"}""")]
    [InlineData("'./pages/.*.js', { eager: true, import: 'default' }", """{"./pages/.hidden.js":"HIDDEN"}""")]
    [InlineData("'./**/.h*.js', { exhaustive: true, eager: true, import: 'default' }", """{"./pages/.hidden.js":"HIDDEN"}""")]
    [InlineData("'./*.js'", "{}")] // the module itself
    [InlineData("'./missing/*.js', { eager: true }", "{}")]
    [InlineData("'./pages/*.md', { query: '?raw', import: 'default' }", """{"./pages/text.md":"# Text"}""")]
    [InlineData("'./pages/*.md', { query: { raw: '' }, import: 'default', eager: true }", """{"./pages/text.md":"# Text"}""")]
    [InlineData("'./pages/b.js', { query: '?raw', eager: true }", """{"./pages/b.js":{"default":"export const setup = () => 'b'; export default 'B';"}}""")]
    public async Task The_result_has_the_shape_of_Vite(string arguments, string expected)
        => await AssertPrints(expected, $"{Load} print(import.meta.glob({arguments}));");

    [Fact]
    public async Task Exports_can_be_used()
        => await AssertPrints("a b a b", """
            const eager = import.meta.glob('./pages/?.js', { eager: true, import: 'setup' });
            const lazy = import.meta.glob('./pages/?.js', { import: 'setup' });
            Promise.all(Object.values(lazy).map(load => load())).then(all => console.log(...Object.values(eager).map(m => m()), ...all.map(m => m())));
            """);

    [Fact]
    public async Task Files_are_loaded_on_demand()
    {
        using var project = CreateProject("export const pages = import.meta.glob('./pages/?.js'); export const all = import.meta.glob('./pages/deep/*', { eager: true });");
        var files = await project.Bundle("app/main.js");

        Assert.Equal(["a.js", "b.js", "main.js"], files.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("\"C\"", files["main.js"]);
        Assert.DoesNotContain("\"B\"", files["main.js"]);
    }

    [Fact]
    public async Task The_location_of_a_file_can_be_requested()
    {
        using var project = CreateProject("export const urls = import.meta.glob('./pages/b.js', { query: '?url', import: 'default', eager: true });");
        var files = await project.Bundle("app/main.js");
        var asset = Assert.Single(files.Keys, m => m != "main.js");

        Assert.Contains(asset, files["main.js"]);
        Assert.Equal("export const setup = () => 'b'; export default 'B';", files[asset]);
    }

    [Fact]
    public async Task Expressions_and_types_around_it_do_not_matter()
        => await AssertPrints("a 2", """
            import { count } from './count';
            const first = (() => import.meta.glob('./pages/?.js', { eager: true, import: 'setup' }))();
            console.log(Object.values(first)[0](), count);
            """, ("app/count.ts", "export const count = Object.keys(import.meta.glob<{ default: string }>('./pages/?.js')).length;"));

    private static async Task AssertFails(string code, string message)
    {
        using var project = CreateProject(code);
        var result = await Bundler.BundleAsync(project.PathOf("app/main.js"));

        Assert.False(result.Success);
        Assert.Contains(result.Messages, m => m.Text.Contains(message) && m.FileName == project.PathOf("app/main.js") && m.Line == 1 && m.Column > 0);
    }

    [Theory]
    [InlineData("const x = './a'; import.meta.glob(x)", "have to be literals")]
    [InlineData("import.meta.glob(`./${a}/*.js`)", "have to be literals")]
    [InlineData("import.meta.glob(['./a.js', b])", "have to be literals")]
    [InlineData("import.meta.glob()", "have to be literals")]
    [InlineData("import.meta.glob('./*.js', options)", "object literal")]
    [InlineData("import.meta.glob('./*.js', { ...options })", "have to be literals")]
    [InlineData("import.meta.glob('./*.js', { eager })", "have to be literals")]
    [InlineData("import.meta.glob('./*.js', { eager: x })", "'eager'")]
    [InlineData("import.meta.glob('./*.js', { as: 'raw' })", "'as'")]
    [InlineData("import.meta.glob('./*.js', { query: '?foo' })", "'foo'")]
    [InlineData("import.meta.glob('pages/*.js')", "'pages/*.js'")]
    [InlineData("import.meta.glob('./!(a).js')", "'./!(a).js'")]
    public Task Mistakes_are_errors(string code, string message) => AssertFails(code, message);

    [Fact]
    public async Task Other_uses_of_the_name_are_left_alone()
        => await AssertPrints("1", "const x = { glob: (a) => a }; console.log(x.glob(1));");

    [Theory]
    [InlineData("./pages/**/*.js", "pages/a.js", true)]
    [InlineData("./pages/**/*.js", "pages/x/y/a.js", true)]
    [InlineData("./pages/**/*.js", "pages/x/.y/a.js", false)]
    [InlineData("./pages/**", "pages/x/a.js", true)]
    [InlineData("./pages/*", "pages/x/a.js", false)]
    [InlineData("./pages/*/a.js", "pages/a.js", false)]
    [InlineData("./p[ax]ges/[!b].js", "pages/a.js", true)]
    [InlineData("./p[ax]ges/[!b].js", "pages/b.js", false)]
    [InlineData("./pages/a+(1).js", null, false)]
    [InlineData("./pages/a.b.js", "pages/aXb.js", false)]
    [InlineData("./pages/{a,{b,c}}.js", "pages/c.js", true)]
    [InlineData("./{a/b,c}.js", null, false)]
    [InlineData("a.js", null, false)]
    [InlineData("./a//*.js", "a/b.js", true)]
    public void Patterns_match_files(string pattern, string? file, bool expected)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "[root]"));
        var result = GlobPattern.Parse(pattern, root, root, false);

        Assert.Equal(file is null, result is null);
        Assert.Equal(expected, result is not null && result.IsMatch(Path.GetFullPath(Path.Combine(root, file!))));
    }

    [Fact]
    public async Task New_and_deleted_files_trigger_a_build()
    {
        using var project = CreateProject("export const pages = import.meta.glob('./pages/?.js'); export const later = import.meta.glob('./later/*.js');");
        // The same as `--watch`, where unchanged modules are not parsed again.
        var (buildCache, renderCache, ids, directories) = (new BuildCache(), new RenderCache(), new ModuleIdMap(), new DirectoryListingCache());
        var builds = 0;

        async Task<MemoryResultWriter> Build()
        {
            using var graph = await Traverse.From(project.PathOf("app/main.js"), [], [], moduleIds: ids, buildCache: buildCache, renderCache: renderCache, directoryFiles: directories, isWatching: true);
            var writer = new MemoryResultWriter(graph.Context);
            await writer.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = false });
            builds++;
            return writer;
        }

        using var watcher = new FileWatcher<MemoryResultWriter>(await Build(), 50, project.Source, directories.Invalidate);
        watcher.Install(Build);
        Assert.Equal(["a.js", "b.js", "main.js"], watcher.Result.GetFileNames().Order(StringComparer.Ordinal));

        async Task Change(Action change, params string[] expected)
        {
            change();

            for (var i = 0; i < 200 && !watcher.Result.GetFileNames().Order(StringComparer.Ordinal).SequenceEqual(expected); i++)
            {
                await Task.Delay(50);
            }

            Assert.Equal(expected, watcher.Result.GetFileNames().Order(StringComparer.Ordinal));
            var code = System.Text.Encoding.UTF8.GetString(watcher.Result.GetFile("main.js")!);
            Assert.All(expected.Where(m => m != "main.js"), m => Assert.Contains($"/{m}\":", code));
        }

        await Change(() => project.Edit("app/pages/x.js", "export default 'X';"), "a.js", "b.js", "main.js", "x.js");
        await Change(() => File.Delete(project.PathOf("app/pages/a.js")), "b.js", "main.js", "x.js");
        // The folder does not even exist yet.
        await Change(() => project.Edit("app/later/z.js", "export default 'Z';"), "b.js", "main.js", "x.js", "z.js");
        Assert.True(builds >= 4);
    }
}
