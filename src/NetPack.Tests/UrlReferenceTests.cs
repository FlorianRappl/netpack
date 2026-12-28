namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using NetPack.Graph.Writers;
using Xunit;

/// <summary>
/// Files that are referred to by <c>new URL("./file", import.meta.url)</c>, and in particular
/// the scripts of workers in a browser. How it works in Node is part of
/// <c>Projects/urls.txt</c>.
/// </summary>
public class UrlReferenceTests
{
    /// <summary>Runs a script the way a browser runs that of a worker.</summary>
    private const string WorkerHost = """
        import vm from 'node:vm';
        import fs from 'node:fs';
        const self = { location: { href: 'https://example.com/app/worker.js' }, postMessage: m => console.log(JSON.stringify(m)), console, URL, setTimeout };
        self.self = self.globalThis = self;
        vm.runInNewContext(fs.readFileSync(new URL('./worker.js', import.meta.url), 'utf8'), self);
        """;

    [Theory]
    [InlineData(ModuleFormat.Esm)]
    [InlineData(ModuleFormat.Umd)]
    [InlineData(ModuleFormat.SystemJs)]
    public async Task A_worker_is_a_script_of_its_own(ModuleFormat format)
    {
        using var project = new TestProject(
            ("main.js", "import { add } from './shared'; new Worker(new URL('./worker.ts', import.meta.url)); add(); import('./lazy');"),
            ("worker.ts", "import { add } from './shared'; import icon from './icon.png'; import('./lazy').then(m => (self as any).postMessage([m.lazy(), add(), icon, import.meta.url, import.meta.hot === undefined]));"),
            ("shared.ts", "let count = 0; export const add = (): number => ++count;"),
            ("lazy.ts", "import { add } from './shared'; export const lazy = () => add();"),
            ("icon.png", "png"));

        foreach (var minify in new[] { false, true })
        {
            var files = await project.Bundle("main.js", new BundleOptions { Format = format, Minify = minify });

            Assert.Contains("\"./worker.js\"", files["main.js"]);
            Assert.DoesNotContain("import ", files["worker.js"]);
            Assert.DoesNotContain("import.meta", files["worker.js"]);
            // Not even a hint that others have the same modules.
            Assert.DoesNotContain("__netpack_", string.Concat(files.Values));
            var icon = files.Keys.Single(m => m.EndsWith(".png", StringComparison.Ordinal));

            if (await project.Run(WorkerHost) is { } output)
            {
                Assert.Equal($"[1,2,\"https://example.com/app/{icon}\",\"https://example.com/app/worker.js\",true]", output);
            }
        }
    }

    [Theory]
    [InlineData("new Worker(new URL('./x.js', import.meta.url))", "self.a = 1", false)]
    [InlineData("new Worker(new URL('./x.js', import.meta.url), {})", "export const a = import.meta.url", false)]
    [InlineData("new window.Worker(new URL('./x.js', import.meta.url).href, { name: 'a' })", "export const a = 1", false)]
    [InlineData("new SharedWorker(new URL('./x.js', import.meta.url).toString())", "export const a = 1", false)]
    [InlineData("navigator.serviceWorker.register(new URL('./x.js', import.meta.url), { scope: './' })", "export const a = 1", false)]
    [InlineData("new Worker(new URL('./x.js', import.meta.url), { type: 'module' })", "console.log(import.meta.url)", true)]
    [InlineData("new Worker(new URL('./x.js', import.meta.url), { 'type': \"module\" })", "console.log(import.meta.url)", true)]
    [InlineData("navigator.serviceWorker.register(new URL('./x.js', import.meta.url), { type: 'module' })", "console.log(import.meta.url)", true)]
    [InlineData("context.audioWorklet.addModule(new URL('./x.js', import.meta.url))", "console.log(import.meta.url)", true)]
    // Without anything to go by it is a script, unless that would not do.
    [InlineData("start(new URL('./x.js', import.meta.url))", "self.a = 1", false)]
    [InlineData("start(new URL('./x.js', import.meta.url))", "export const a = 1", true)]
    [InlineData("start(new URL('./x.js', import.meta.url))", "await 1", true)]
    [InlineData("start(new URL('./x.js', import.meta.url))", "import 'https://example.com/a.js'", true)]
    [InlineData("start(new URL('./x.js', import.meta.url))", "console.log(import.meta.url)", true)]
    public async Task What_it_is_used_for_decides_about_the_format(string use, string code, bool isModule)
    {
        using var project = new TestProject(("main.js", use), ("x.js", code));
        var files = await project.Bundle("main.js");

        Assert.Contains("new URL(\"./x.js\", import.meta.url)", files["main.js"]);
        Assert.Equal(!isModule, files["x.js"].StartsWith("(function () {", StringComparison.Ordinal));
        Assert.Equal(isModule && code.Contains("import.meta"), files["x.js"].Contains("import.meta"));
    }

    [Theory]
    [InlineData("new URL(name, import.meta.url)")]
    [InlineData("new URL(`./${name}.js`, import.meta.url)")]
    [InlineData("new URL('./x.js', location.href)")]
    [InlineData("new URL('./x.js')")]
    [InlineData("new URL('./', import.meta.url)")]
    [InlineData("new URL('.', import.meta.url)")]
    [InlineData("new URL('./folder', import.meta.url)")]
    [InlineData("new URL('/x.js', import.meta.url)")]
    [InlineData("new URL('//example.com/x.js', import.meta.url)")]
    [InlineData("new URL('data:,x', import.meta.url)")]
    [InlineData("new Worker('./x.js')")]
    public async Task Everything_else_stays(string code)
    {
        using var project = new TestProject(("main.js", $"const name = 'x'; console.log({code});"), ("x.js", ""), ("folder/index.js", ""));
        var files = await project.Bundle("main.js");

        Assert.Equal(["main.js"], files.Keys);
        Assert.Contains(code.Replace('\'', '"'), files["main.js"]);
    }

    [Fact]
    public async Task Modules_that_only_a_worker_loads_have_no_file()
    {
        using var project = new TestProject(
            ("main.js", "new Worker(new URL('./a.js', import.meta.url)); new Worker(new URL('./b.js', import.meta.url));"),
            ("a.js", "import './shared.js'; import('./lazy.js'); new Worker(new URL('./nested.js', import.meta.url));"),
            ("b.js", "import './shared.js'; import('./lazy.js');"),
            ("nested.js", "import('./lazy.js'); fetch(new URL('./page.html', import.meta.url));"),
            ("page.html", "<!doctype html><script type=\"module\" src=\"./page.js\"></script>"),
            ("page.js", "import './shared.js'"), ("shared.js", "console.log('shared')"), ("lazy.js", "console.log('lazy')"));
        var files = await project.Bundle("main.js", new BundleOptions { SplitChunks = new() { Chunks = "all", MinSize = 0 } });

        Assert.Equal(["a.js", "b.js", "main.js", "nested.js", "page.html", "page.js"], files.Keys.Order(StringComparer.Ordinal));
        Assert.All(new[] { "a.js", "b.js", "nested.js" }, m => Assert.Contains("console.log(\"lazy\")", files[m]));
    }

    [Fact]
    public async Task A_script_that_is_also_imported_exists_twice()
    {
        using var project = new TestProject(
            ("main.js", "import { a } from './worker.js'; console.log(a); new Worker(new URL('./worker.js', import.meta.url)); import('./other.js'); new Worker(new URL('./other.js', import.meta.url));"),
            ("worker.js", "export const a = 'worker';"), ("other.js", "export const b = 'other';"));
        var files = await project.Bundle("main.js");

        Assert.Equal(["main.js", "other-2.js", "other.js", "worker.js"], files.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("\"worker\"", files["main.js"]);
        Assert.Contains("export", files["other.js"]);
        Assert.Contains("new URL(\"./other-2.js\", import.meta.url)", files["main.js"]);
        Assert.DoesNotContain("export {", files["other-2.js"]);
        Assert.DoesNotContain("export default", files["other-2.js"]);
    }

    [Fact]
    public async Task Names_and_locations_follow_the_options()
    {
        using var project = new TestProject(
            ("main.js", "new Worker(new URL('./worker.js', import.meta.url)); use(new URL('./styles.css', import.meta.url), new URL('./a.svg#icon', import.meta.url));"),
            ("worker.js", "console.log(1);"), ("styles.css", "@import './b.css'; .a { color: red }"), ("b.css", ".b { color: red }"), ("a.svg", "<svg/>"));
        var files = await project.Bundle("main.js", new BundleOptions { EntryNames = "[name]-[hash]", PublicPath = "/static" });
        var main = files.Single(m => m.Key.StartsWith("main-", StringComparison.Ordinal)).Value;

        foreach (var (name, content) in files.Where(m => !m.Key.StartsWith("main-", StringComparison.Ordinal)))
        {
            Assert.Contains($"new URL(\"/static/{name}{(name.EndsWith(".svg", StringComparison.Ordinal) ? "#icon" : "")}\", import.meta.url)", main);
        }

        Assert.Contains(".b", files.Single(m => m.Key.EndsWith(".css", StringComparison.Ordinal)).Value);
        var before = files.Keys.ToList();
        project.Edit("worker.js", "console.log(2);");
        files = await project.Bundle("main.js", new BundleOptions { EntryNames = "[name]-[hash]", PublicPath = "/static" });
        // Both the worker and what refers to it.
        Assert.Equal(2, files.Keys.Except(before).Count());
    }

    [Fact]
    public async Task A_small_file_can_be_inlined()
    {
        using var project = new TestProject(("main.js", "fetch(new URL('./a.txt?inline=always', import.meta.url));"), ("a.txt", "a"));
        var files = await project.Bundle("main.js");

        Assert.Equal(["main.js"], files.Keys);
        Assert.Contains("fetch(new URL(\"data:text/plain;base64,YQ==\"))", files["main.js"]);
    }

    [Fact]
    public async Task The_dev_server_does_not_update_a_worker_in_place()
    {
        using var project = new TestProject(("main.js", "new Worker(new URL('./worker.js', import.meta.url));"), ("worker.js", "console.log(1);"));
        using var graph = await Traverse.From(project.PathOf("main.js"), [], [], devServer: true, quiet: true);
        var writer = new MemoryResultWriter(graph.Context);
        await writer.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = true });

        Assert.DoesNotContain("__hot", System.Text.Encoding.UTF8.GetString(writer.GetFile("worker.js")!));
        Assert.Single(graph.Context.ModuleFactories);
    }

    [Fact]
    public async Task The_metafile_knows_the_reference()
    {
        using var project = new TestProject(("main.js", "new Worker(new URL('./worker.js', import.meta.url));"), ("worker.js", "console.log(1);"));
        var path = Path.Combine(project.Root, "meta.json");
        await project.Bundle("main.js", new BundleOptions { MetafilePath = path });
        var meta = await File.ReadAllTextAsync(path);

        Assert.Contains("\"new-url\"", meta);
        Assert.Contains("\"./worker.js\"", meta);
    }
}
