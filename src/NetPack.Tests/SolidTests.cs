namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using Xunit;

public class SolidTests
{
    private static async Task<bool> DetectSolid(string packageJson)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netpack-solid-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "package.json"), packageJson);
            // A plain JS entry (no JSX) so detection is exercised without invoking
            // the Node/Babel toolchain.
            await File.WriteAllTextAsync(Path.Combine(dir, "main.js"), "export const x = 1;");

            using var graph = await Traverse.From(Path.Combine(dir, "main.js"), Array.Empty<string>(), Array.Empty<string>());
            return graph.Context.UseSolid;
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Jsx_files_are_treated_as_javascript_modules()
    {
        // `.jsx`/`.tsx` land in a JS bundle; for a Solid project they're compiled by
        // babel-preset-solid over the Node bridge at process time.
        Assert.Equal(".js", Helpers.GetType(".jsx"));
        Assert.Equal(".js", Helpers.GetType(".tsx"));
    }

    [Fact]
    public async Task Solid_is_detected_when_solid_js_is_a_dependency()
    {
        Assert.True(await DetectSolid("{\"dependencies\":{\"solid-js\":\"^1.8.0\"}}"));
    }

    [Fact]
    public async Task Solid_detection_defers_to_react_when_both_present()
    {
        // React wins the JSX runtime, so Solid's transform stays off.
        Assert.False(await DetectSolid(
            "{\"dependencies\":{\"solid-js\":\"^1.8.0\",\"react\":\"^18.0.0\"}}"));
    }

    [Fact]
    public async Task Solid_is_off_without_the_dependency()
    {
        Assert.False(await DetectSolid("{}"));
    }

    [Theory]
    [InlineData(false, "solid-js", "solid.js", "production.js")]
    [InlineData(true, "solid-js", "solid.js", "development.js")]
    [InlineData(true, "react", "other.js", "production.js")]
    public async Task Packages_provide_what_solid_needs(bool devServer, string framework, string library, string build)
    {
        using var project = new TestProject(
            ("package.json", $$$"""{"dependencies":{"{{{framework}}}":"*"}}"""),
            ("main.js", "import 'library'; import 'build';"),
            ("node_modules/library/package.json", """{"name":"library","exports":{"solid":"./solid.js","default":"./other.js"}}"""),
            ("node_modules/library/solid.js", ""),
            ("node_modules/library/other.js", ""),
            ("node_modules/build/package.json", """{"name":"build","exports":{"development":"./development.js","default":"./production.js"}}"""),
            ("node_modules/build/development.js", ""),
            ("node_modules/build/production.js", ""));
        using var graph = await Traverse.From(project.PathOf("main.js"), [], [], devServer: devServer);

        Assert.Equal(new[] { build, library, "main.js" }.Order(), graph.Context.Modules.Values.Select(m => Path.GetFileName(m.FileName)).Order());
        // It is not installed.
        Assert.False(graph.Context.SolidRefresh);
    }

    [Fact]
    public async Task Scripts_without_jsx_are_not_parsed_again()
    {
        using var project = new TestProject(
            ("package.json", """{"dependencies":{"solid-js":"*"}}"""),
            ("main.js", "import { a } from './a'; import { b } from 'library'; console.log(a, b);"),
            ("a.ts", "export const a: number = 1;"),
            ("node_modules/library/package.json", """{"name":"library","main":"index.js"}"""),
            ("node_modules/library/index.js", "export const b = 2;"));
        var cache = new BuildCache();

        using (await Traverse.From(project.PathOf("main.js"), [], [], buildCache: cache))
        {
            Assert.Equal(0, cache.Hits);
        }

        cache.ResetCounters();
        project.Edit("a.ts", "export const a: number = 3;");
        using var graph = await Traverse.From(project.PathOf("main.js"), [], [], buildCache: cache);

        Assert.True(graph.Context.UseSolid);
        // Only what was changed.
        Assert.Equal((2, 1), (cache.Hits, cache.Misses));
        Assert.Contains("= 3", graph.Context.JsFragments.Single(m => Path.GetFileName(m.Key.FileName) == "a.ts").Value.Ast.Source);
    }

    /// <summary>With the real compiler.</summary>
    [Trait("Category", "Corpus")]
    public class Compiled
    {
        private static TestProject Create(params (string Name, string Content)[] files)
        {
            Assert.True(Corpus.IsInstalled, "The packages are not installed, run ./corpus.sh");

            return new TestProject([
                ("package.json", """{"dependencies":{"solid-js":"*"}}"""),
                ("index.html", """<!doctype html><html><head></head><body><div id="root"></div><script type="module" src="./main.jsx"></script></body></html>"""),
                ("main.jsx", "import { render } from 'solid-js/web'; import App from './App'; render(() => <App name='x' />, document.getElementById('root'));"),
                .. files,
            ]).WithPackages(Corpus.NodeModules);
        }

        private const string Component = """
            import { createSignal } from 'solid-js';
            export default function App(props: { name: string }) {
              const [count, setCount] = createSignal<number>(0);
              return <h1 onClick={() => setCount((n) => n + 1)}>{props.name}{count()}</h1>;
            }
            """;

        [CorpusTheory]
        [InlineData(Platform.Node)]
        [InlineData(Platform.Deno)]
        public async Task Components_are_rendered_on_the_server(Platform platform)
        {
            using var project = Create(("App.tsx", Component), ("server.jsx", "import { renderToString } from 'solid-js/web'; import App from './App'; console.log(renderToString(() => <App name='<x>' />));"));
            await project.Bundle("server.jsx", new BundleOptions { Platform = platform });
            Assert.Equal("<h1>&lt;x>0</h1>", (await project.Run("import './server.js';"))!.Replace("<!--$-->", "").Replace("<!--/-->", ""));
        }

        [CorpusFact]
        public async Task The_page_takes_over_what_the_server_rendered()
        {
            using var project = Create(
                ("App.tsx", Component),
                ("server.jsx", "import { renderToString, generateHydrationScript } from 'solid-js/web'; import App from './App'; export const html = renderToString(() => <App name='x' />); export const script = generateHydrationScript();"),
                ("client.jsx", "import { hydrate } from 'solid-js/web'; import App from './App'; export default (target) => hydrate(() => <App name='x' />, target);"));
            await project.Bundle("client.jsx", new BundleOptions { Hydratable = true });
            var client = Path.Combine(project.Output, "client.js").Replace('\\', '/');
            await project.Bundle("server.jsx", new BundleOptions { Hydratable = true, Platform = Platform.Node });
            await File.WriteAllTextAsync(Path.Combine(project.Output, "package.json"), """{"type":"module"}""");
            await File.WriteAllTextAsync(Path.Combine(project.Output, "check.js"), $$"""
                import { html, script } from "./server.js";
                import { pathToFileURL } from "node:url";
                (0, eval)(script.replace(/<\/?script>/g, ""));
                const root = document.querySelector("#root");
                root.innerHTML = html;
                const h1 = root.querySelector("h1");
                const { default: hydrate } = await import(pathToFileURL("{{client}}"));
                hydrate(root);
                h1.click();
                await until(() => h1.textContent === "x1");
                console.log(root.querySelectorAll("h1").length, root.querySelector("h1") === h1);
                """);
            Assert.Equal("1 true", await NodeProcess.RunAsync(Path.Combine(Corpus.Root, "run.mjs"), project.Output, "check.js"));
        }

        [CorpusFact]
        public async Task Edits_do_not_reload_the_page()
        {
            const string child = "import { createSignal } from 'solid-js'; export function Child(props) { const [count, setCount] = createSignal(0); return <button onClick={() => setCount(count() + props.step)}>{count()}</button>; }";
            using var project = Create(
                ("App.jsx", "import { createSignal } from 'solid-js'; import { Child } from './Child'; import { suffix } from './suffix'; export default function App(props) { const [n, setN] = createSignal(0); return <><h1 onClick={() => setN(n() + 1)}>{props.name}{n()}{suffix}</h1><Child step={1} /></>; }"),
                ("Child.jsx", child),
                ("suffix.js", "export const suffix = '';"));
            var output = await HotReload.Run(project, "index.html", """
                const text = () => console.log(document.querySelector('h1').textContent, document.querySelector('button').textContent);
                await click('h1');
                await click('button');
                text();
                await update();
                await click('button');
                text();
                await update();
                text();
                await update();
                text();
                await update();
                """,
                () => project.Edit("Child.jsx", child.Replace("{count()}<", "{count()}!<")),
                () => project.Edit("Child.jsx", child.Replace("{count()}<", "{count()}!<").Replace("createSignal(0)", "createSignal(5)")),
                // The component that imports it takes care of it.
                () => project.Edit("suffix.js", "export const suffix = '?';"),
                // This component did not exist, i.e. there is nothing to replace.
                () => project.Edit("App.jsx", "const Other = () => <i>other</i>; export default Other;"));

            // The state is kept if only the markup is different. Otherwise what was changed
            // starts from scratch, but nothing else.
            Assert.Equal("x1 1\nx1 2!\nx1 5!\nx0? 5!\nRELOAD", output);
        }

        [CorpusFact]
        public async Task A_broken_component_is_an_error()
        {
            using var project = Create(("App.jsx", "export default () => <b>;"));
            var error = await Assert.ThrowsAsync<BuildFailedException>(() => project.Bundle("main.jsx"));
            Assert.Contains("App.jsx", Assert.Single(error.Messages).ToString());
        }
    }
}
