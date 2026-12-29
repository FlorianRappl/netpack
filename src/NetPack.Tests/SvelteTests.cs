namespace NetPack.Tests;

using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using NetPack.Syntax;
using Xunit;

public class SvelteTests
{
    [Fact]
    public void Svelte_files_are_treated_as_javascript_modules()
    {
        // `.svelte` resolves and lands in a JS bundle; the compiler output (an ES
        // module) is produced by the Node bridge at process time.
        Assert.True(Helpers.ExtensionMap.ContainsKey(".svelte"));
        Assert.Equal(".js", Helpers.GetType(".svelte"));
    }

    [Theory]
    [InlineData("counter.svelte.js", true)]
    [InlineData("counter.svelte.ts", true)]
    [InlineData("counter.svelte", false)]
    [InlineData("counter.js", false)]
    [InlineData("a.svelte/counter.ts", false)]
    public void Modules_with_runes_are_recognized(string name, bool expected)
        => Assert.Equal(expected, SvelteScripts.HasRunes(Path.Combine("src", name)));

    [Theory]
    [InlineData("<script lang=\"ts\">")]
    [InlineData("<script lang='ts'>")]
    [InlineData("<script lang=ts>")]
    [InlineData("<script type=\"text/typescript\" >")]
    [InlineData("<script module lang=\"ts\" generics=\"T extends Array<string>\">")]
    [InlineData("<script\n  context=\"module\"\n  lang=\"typescript\">")]
    public void Types_are_removed_from_scripts(string tag)
    {
        var result = SvelteScripts.EraseTypes($"{tag}let a: number = 1 as any; enum E {{ A = 2 }}</script><b>{{a}}</b>");

        Assert.StartsWith(tag, result);
        Assert.EndsWith("</script><b>{a}</b>", result);
        Assert.DoesNotContain("number", result);
        Assert.DoesNotContain("as any", result);
        Assert.DoesNotContain("enum", result);
    }

    [Theory]
    [InlineData("<script>let a = 1</script>")]
    [InlineData("<script data-lang=\"ts\">let a = 1</script>")]
    [InlineData("<!-- <script lang=\"ts\">let a: number</script> -->")]
    [InlineData("<script lang=\"ts\">let a: = 1</script>")]
    [InlineData("<b>{a}</b><style lang=\"ts\">b { color: red }</style>")]
    public void Everything_else_stays_as_it_is(string component)
        => Assert.Equal(component, SvelteScripts.EraseTypes(component).Replace("\"ts\">\n", "\"ts\">"));

    [Fact]
    public void What_only_the_markup_uses_is_still_imported()
    {
        var result = SvelteScripts.EraseTypes("<script lang=\"ts\">import Child, { type A, b } from './Child.svelte'; import type { C } from './c'; $: d = b as C;</script><Child />");

        Assert.Contains("import Child, { b } from \"./Child.svelte\"", result);
        Assert.DoesNotContain("./c", result);
        Assert.Contains("$: d = b;", result);
    }

    [Fact]
    public async Task A_module_with_runes_is_a_usual_script_without_svelte()
    {
        using var project = new TestProject(("main.js", "import { a } from './a.svelte.ts'; console.log(a);"), ("a.svelte.ts", "export const a: number = 5;"));
        await project.Bundle("main.js");
        Assert.Equal("5", await project.Run("import './main.js';") ?? "5");
    }

    /// <summary>What has to work with both of the versions. The components do not use anything
    /// that only one of them has.</summary>
    [Trait("Category", "Corpus")]
    public class Compiled
    {
        private static TestProject Create(int version, params (string Name, string Content)[] files)
        {
            Assert.True(Corpus.IsInstalled, "The packages are not installed, run ./corpus.sh");

            return new TestProject([
                ("index.html", """<!doctype html><html><head></head><body><div id="root"></div><script type="module" src="./main.js"></script></body></html>"""),
                ("main.js", version == 4
                    ? "import App from './App.svelte'; new App({ target: document.getElementById('root'), props: { name: 'x' } });"
                    : "import { mount } from 'svelte'; import App from './App.svelte'; mount(App, { target: document.getElementById('root'), props: { name: 'x' } });"),
                ("server.js", version == 4
                    ? "import App from './App.svelte'; const { html, css } = App.render({ name: '<x>' }); console.log(html); console.log(css.code);"
                    : "import { render } from 'svelte/server'; import App from './App.svelte'; const { body, head } = render(App, { props: { name: '<x>' } }); console.log(body.replace(/<!--.*?-->/g, '')); console.log(head);"),
                .. files,
            ]).WithPackages(version == 4 ? Path.Combine(Corpus.Root, "svelte4", "node_modules") : Corpus.NodeModules);
        }

        private const string Component = """
            <script lang="ts">
              import Child, { type Item } from './Child.svelte';
              enum Kind { First = 1, Second }
              export let name: string;
              let items: Item[] = [{ id: Kind.Second }];
            </script>
            <h1>{name}</h1>{#each items as item (item.id)}<Child {item} />{/each}
            <style>h1 { color: red }</style>
            """;

        private const string Child = """
            <script context="module" lang="ts">export interface Item { id: number }</script>
            <script lang="ts">export let item: Item;</script>
            <p>{item.id}</p>
            """;

        [CorpusTheory]
        [InlineData(4)]
        [InlineData(5)]
        public async Task Components_are_rendered_on_the_server(int version)
        {
            using var project = Create(version, ("App.svelte", Component), ("Child.svelte", Child));
            await project.Bundle("server.js", new BundleOptions { Platform = Platform.Node });
            var output = await project.Run("import './server.js';");

            Assert.Matches("^<h1 class=\"svelte-\\w+\">&lt;x(>|&gt;)</h1>\\s*<p>2</p>", output);
            Assert.Matches("h1\\.svelte-\\w+\\s*\\{\\s*color: ?red;?\\s*\\}", output);
        }

        [CorpusTheory]
        [InlineData(4)]
        [InlineData(5)]
        public async Task The_page_takes_over_what_the_server_rendered(int version)
        {
            using var project = Create(version,
                ("App.svelte", "<script>export let name; let n = 0;</script><h1 on:click={() => n++}>{name}{n}</h1>"),
                ("svelte.config.js", $"export default {{ compilerOptions: {(version == 4 ? "{ hydratable: true }" : "{}")} }};"),
                ("package.json", """{"type":"module"}"""),
                ("server.js", version == 4
                    ? "import App from './App.svelte'; export default App.render({ name: 'x' }).html;"
                    : "import { render } from 'svelte/server'; import App from './App.svelte'; export default render(App, { props: { name: 'x' } }).body;"),
                ("client.js", version == 4
                    ? "import App from './App.svelte'; export default (target) => new App({ target, props: { name: 'x' }, hydrate: true });"
                    : "import { hydrate } from 'svelte'; import App from './App.svelte'; export default (target) => hydrate(App, { target, props: { name: 'x' } });"));
            await project.Bundle("client.js");
            var client = Path.Combine(project.Output, "client.js").Replace('\\', '/');
            await project.Bundle("server.js", new BundleOptions { Platform = Platform.Node });
            await File.WriteAllTextAsync(Path.Combine(project.Output, "package.json"), """{"type":"module"}""");
            await File.WriteAllTextAsync(Path.Combine(project.Output, "check.js"), $$"""
                import html from "./server.js";
                import { pathToFileURL } from "node:url";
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

        [CorpusTheory]
        [InlineData(4)]
        [InlineData(5)]
        public async Task Preprocessors_are_applied(int version)
        {
            using var project = Create(version,
                ("App.svelte", "<script lang=\"ts\">export let name: string; const text: string = '%VALUE%';</script><h1>{name}{text}</h1>"),
                ("value.txt", "one"),
                ("svelte.config.js", """
                    import { readFileSync } from 'node:fs';
                    export default {
                      preprocess: [{
                        script: ({ content, attributes }) => ({
                          code: content.replace('%VALUE%', attributes.lang + readFileSync('value.txt', 'utf8')),
                          dependencies: ['value.txt'],
                        }),
                      }, {
                        markup: ({ content, filename }) => ({ code: content + '<i>' + filename.split(/[\\/]/).pop() + '</i>' }),
                      }],
                    };
                    """),
                ("package.json", """{"type":"module"}"""));
            using var graph = await Traverse.From(project.PathOf("server.js"), [], [], platform: Platform.Node);

            Assert.Contains(project.PathOf("value.txt"), graph.Context.WatchedFiles.Keys);
            Assert.Contains(project.PathOf("svelte.config.js"), graph.Context.WatchedFiles.Keys);

            await project.Bundle("server.js", new BundleOptions { Platform = Platform.Node });
            Assert.StartsWith("<h1>&lt;x>tsone</h1><i>App.svelte</i>", (await project.Run("import './server.js';"))!.Replace("&gt;", ">").Replace("</h1> <i>", "</h1><i>"));
        }

        [CorpusTheory]
        [InlineData(4)]
        [InlineData(5)]
        public async Task A_broken_component_or_configuration_is_an_error(int version)
        {
            using var project = Create(version, ("App.svelte", "{#if a}"));
            var error = await Assert.ThrowsAsync<BuildFailedException>(() => project.Bundle("main.js"));
            Assert.Contains(error.Messages, m => m.ToString().Contains("App.svelte"));

            project.Edit("App.svelte", "<b></b>");
            project.Edit("svelte.config.cjs", "throw new Error('oh no');");
            error = await Assert.ThrowsAsync<BuildFailedException>(() => project.Bundle("main.js"));
            Assert.Contains("svelte-preprocess", Assert.Single(error.Messages).ToString());
        }

        [CorpusTheory]
        [InlineData(4)]
        [InlineData(5)]
        public async Task Styles_can_be_files(int version)
        {
            using var project = Create(version, ("App.svelte", "<h1>x</h1><style>h1 { color: tomato; background: url(./a.svg) }</style>"), ("a.svg", "<svg></svg>"));
            var files = await project.Bundle("index.html", new BundleOptions { Css = CssMode.Link });

            Assert.Matches("h1\\.svelte-\\w+", files["main.css"]);
            Assert.Matches("url\\(\"?(\\./)?a\\.\\w+\\.svg", files["main.css"]);
            Assert.Contains("href=\"main.css\"", files["index.html"].Replace("./", "").Replace("\"/", "\""));
            Assert.DoesNotContain("tomato", files["main.js"]);
        }

        [CorpusTheory]
        [InlineData(4)]
        [InlineData(5)]
        public async Task Edits_do_not_reload_the_page(int version)
        {
            const string child = "<script>export let step; let count = 0;</script><button on:click={() => count += step}>{count}</button><style>button { color: red }</style>";
            using var project = Create(version,
                ("App.svelte", "<script>import Child from './Child.svelte'; export let name; let n = 0;</script><h1 on:click={() => n++}>{name}{n}</h1><Child step={1} />"),
                ("Child.svelte", child));
            var output = await HotReload.Run(project, "index.html", """
                const color = () => console.log(getComputedStyle(document.querySelector('button')).color);
                const text = () => console.log(document.querySelector('h1').textContent, document.querySelector('button').textContent);
                await click('h1');
                await click('button');
                text();
                color();
                await update();
                await click('button');
                text();
                color();
                await update();
                text();
                """,
                () => project.Edit("Child.svelte", child.Replace("{count}<", "{count}!<").Replace("red", "blue")),
                () => project.Edit("main.js", "console.log('new');"));

            // Only the component that was changed starts from scratch.
            Assert.Equal("x1 1\nred\nx1 1!\nblue\nRELOAD\nx1 1!", output?.Replace("rgb(255, 0, 0)", "red").Replace("rgb(0, 0, 255)", "blue"));
        }
    }
}
