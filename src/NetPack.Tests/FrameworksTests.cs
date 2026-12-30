namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Commands;
using NetPack.Config;
using NetPack.Graph;
using NetPack.Graph.Bundles;
using NetPack.Syntax;
using Xunit;

/// <summary>The option <c>frameworks</c>, i.e. what is different from the automatic detection.</summary>
public class FrameworksTests
{
    private static Dictionary<string, FrameworkConfig> Off(string name) => new() { [name] = FrameworkConfig.Off };

    private static Dictionary<string, FrameworkConfig> Solid(params string[] include) => new() { ["solid"] = FrameworkConfig.For(include) };

    // -- options -------------------------------------------------------------------

    [Theory]
    [InlineData("bundle", """{ "angular": false, "solid": { "include": "src/solid/" } }""", "angular=false solid=src/solid/")]
    [InlineData("serve", """{ "solid": { "include": ["a", "b/**/*.tsx"] } }""", "solid=a solid=b/**/*.tsx")]
    [InlineData("analyze", """{ "vue": false }""", "vue=false")]
    public void Presets_can_have_the_option(string verb, string json, string expected)
    {
        using var project = new TestProject();
        project.Edit("p.json", $$"""{ "frameworks": {{json}} }""");
        string[] preset = ["--preset", project.PathOf("p.json")];

        Assert.Equal([verb, "a.js", "--frameworks", .. expected.Split(' ')], Arguments.Normalize(Assert.Single(PresetArgs.Apply([verb, "a.js", .. preset]))));
        // The command line wins.
        Assert.Equal([verb, "a.js", "--frameworks", "svelte=false"], Arguments.Normalize(Assert.Single(PresetArgs.Apply([verb, "--frameworks", "svelte=false", "a.js", .. preset]))));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("\"src\"")]
    [InlineData("{}")]
    [InlineData("""{ "include": [] }""")]
    [InlineData("""{ "include": [1] }""")]
    [InlineData("""{ "include": "src", "exclude": "src/a" }""")]
    public void What_has_no_effect_is_refused(string value)
    {
        using var project = new TestProject(("p.json", $$"""{ "frameworks": { "solid": {{value}} } }"""));
        var error = Assert.Throws<InvalidOperationException>(() => Presets.Resolve([project.PathOf("p.json")], project.Source));
        Assert.Contains("A framework is either false or an object with \"include\"", error.Message);
    }

    [Fact]
    public void Values_of_the_command_line_add_up()
    {
        var frameworks = BundleCommand.ParseFrameworks(["solid=a", "vue=false", "solid=b"]);

        Assert.Equal(["a", "b"], frameworks["solid"].Include);
        Assert.Null(frameworks["vue"].Include);
        Assert.All(["solid", "solid=", "solid=true", "=false"], m => Assert.Throws<InvalidOperationException>(() => BundleCommand.ParseFrameworks([m])));
    }

    [Theory]
    [InlineData("react", null, "Unknown framework 'react'")]
    [InlineData("vue", "src", "can only be turned off")]
    [InlineData("solid", "!src", "is not valid")]
    [InlineData("solid", "src/+(a|b)", "is not valid")]
    public async Task Mistakes_are_reported(string name, string? include, string expected)
    {
        using var project = new TestProject(("main.js", ""));
        var frameworks = new Dictionary<string, FrameworkConfig> { [name] = include is null ? FrameworkConfig.Off : FrameworkConfig.For(include) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Traverse.From(project.PathOf("main.js"), [], [], frameworks: frameworks));
        Assert.Contains(expected, error.Message);
    }

    // -- off -----------------------------------------------------------------------

    [Theory]
    [InlineData("vue")]
    [InlineData("svelte")]
    [InlineData("astro")]
    public async Task Components_need_their_framework(string name)
    {
        using var project = new TestProject(
            ("main.js", $"import a from './a.{name}'; console.log(a);"),
            ($"a.{name}", "<h1>Hello</h1>"));

        var result = await Bundler.BundleAsync(project.PathOf("main.js"), new() { Frameworks = Off(name) });
        Assert.Contains($"the framework '{name}' is turned off", Assert.Single(result.Messages).Text);
        Assert.False(result.Success);

        // Now it is up to the project what these files are.
        var files = await project.Bundle("main.js", new() { Frameworks = Off(name), Loader = new Dictionary<string, string> { [$".{name}"] = "text" } });
        Assert.Contains("\"<h1>Hello</h1>\"", files["main.js"]);
    }

    [Fact]
    public async Task Angular_is_not_looked_for()
    {
        using var project = new TestProject(
            ("tsconfig.json", """{"compilerOptions":{"experimentalDecorators":true}}"""),
            ("main.ts", "import { Component } from '@angular/core'; @Component({ templateUrl: './a.html' }) export class App {}"),
            ("node_modules/@angular/core/package.json", """{"name":"@angular/core","main":"index.js"}"""),
            ("node_modules/@angular/core/index.js", "function getCompilerFacade() {} export const Component = () => (m) => m; console.log(ngDevMode, getCompilerFacade);"));

        // The compiler is not installed, so it would fail otherwise.
        var main = (await project.Bundle("main.ts", new() { Frameworks = Off("angular") }))["main.js"];
        Assert.Contains("templateUrl: \"./a.html\"", main);
        Assert.Contains("ngDevMode", main);
        Assert.False((await Bundler.BundleAsync(project.PathOf("main.ts"))).Success);
    }

    [Fact]
    public async Task Cached_scripts_depend_on_the_frameworks()
    {
        using var project = new TestProject(("main.js", "console.log(1);"));
        var cache = new BuildCache();

        foreach (var (frameworks, hits) in new[] { (null, 0), (Off("angular"), 0), (Off("angular"), 1) })
        {
            cache.ResetCounters();
            using var graph = await Traverse.From(project.PathOf("main.js"), [], [], buildCache: cache, frameworks: frameworks);
            Assert.Equal(hits, cache.Hits);
        }
    }

    // -- Solid ---------------------------------------------------------------------

    [Theory]
    [InlineData("""{"dependencies":{"solid-js":"*"}}""", null, true)]
    [InlineData("""{"dependencies":{"solid-js":"*"}}""", "", false)]
    [InlineData("""{"dependencies":{"solid-js":"*","react":"*"}}""", null, false)]
    [InlineData("""{"dependencies":{"solid-js":"*","react":"*"}}""", "solid", true)]
    [InlineData("{}", "solid", true)]
    public async Task Solid_does_not_depend_on_the_packages(string packageJson, string? include, bool expected)
    {
        using var project = new TestProject(("package.json", packageJson), ("main.js", ""), ("solid/a.js", ""));
        var frameworks = include is null ? null : include == "" ? Off("solid") : Solid(include);
        using var graph = await Traverse.From(project.PathOf("main.js"), [], [], frameworks: frameworks);

        Assert.Equal(expected, graph.Context.UseSolid);
        Assert.Equal(expected, graph.Context.UserConditions.Contains("solid"));
        Assert.Empty(graph.Context.Messages);
    }

    [Fact]
    public async Task Missing_folder_is_a_warning()
    {
        using var project = new TestProject(("main.js", ""), ("solid/a.js", ""));
        using var graph = await Traverse.From(project.PathOf("main.js"), [], [], frameworks: Solid("solid", "solids/", "solid/*.tsx"));

        var message = Assert.Single(graph.Context.Messages);
        Assert.Equal(DiagnosticSeverity.Warning, message.Severity);
        Assert.Contains("'solids/'", message.Text);
    }

    [Fact]
    public async Task Astro_site_has_one_meaning_of_jsx()
    {
        using var project = new TestProject(("pages/index.astro", "<h1>Hello</h1>"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Traverse.From(project.PathOf("pages"), [], [], frameworks: Solid("src")));
        Assert.Contains("only be one meaning of JSX", error.Message);
    }

    /// <summary>React and Solid in the same project, with the real compiler.</summary>
    [Trait("Category", "Corpus")]
    public class Mixed
    {
        private static TestProject Create(params (string Name, string Content)[] files)
            => new TestProject([
                ("package.json", """{"dependencies":{"solid-js":"*","react":"*","react-dom":"*"}}"""),
                ("index.html", """<!doctype html><html><head></head><body><div id="r"></div><div id="s"></div><script type="module" src="./main.js"></script></body></html>"""),
                ("main.js", "import './react/main'; import './solid/main';"),
                ("react/main.jsx", "import React from 'react'; import { createRoot } from 'react-dom/client'; import { App } from './App'; createRoot(document.getElementById('r')).render(<App />);"),
                ("react/App.jsx", "import React, { useState } from 'react'; export function App() { const [n, setN] = useState(0); return <button onClick={() => setN(n + 1)}>react {n}</button>; }"),
                ("solid/main.jsx", "import { render } from 'solid-js/web'; import { App } from './App'; render(() => <App />, document.getElementById('s'));"),
                ("solid/App.jsx", "import { createSignal } from 'solid-js'; export function App() { const [n, setN] = createSignal(0); return <button onClick={() => setN(n() + 1)}>solid {n()}</button>; }"),
                .. files,
            ]).WithPackages(Corpus.NodeModules);

        [CorpusTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Both_run_on_the_same_page(bool minify)
        {
            using var project = Create();
            await project.Bundle("index.html", new() { Frameworks = Solid("solid/"), Minify = minify });
            await File.WriteAllTextAsync(Path.Combine(project.Output, "package.json"), """{"type":"module"}""");
            await File.WriteAllTextAsync(Path.Combine(project.Output, "check.js"), """
                const [r, s] = ["#r", "#s"].map((m) => document.querySelector(m));
                await until(() => r.querySelector("button") && s.querySelector("button"));
                r.querySelector("button").click();
                s.querySelector("button").click();
                await until(() => r.textContent === "react 1" && s.textContent === "solid 1");
                console.log(r.textContent, s.textContent);
                """);
            Assert.Equal("react 1 solid 1", await NodeProcess.RunAsync(Path.Combine(Corpus.Root, "run.mjs"), project.Output, "index.html", Path.Combine(project.Output, "check.js")));
        }

        [CorpusTheory]
        [InlineData("solid")]
        [InlineData("./solid/")]
        [InlineData("solid/**")]
        [InlineData("solid/*.jsx")]
        [InlineData("**/solid")]
        [InlineData("solid/App.jsx", "solid/main.jsx")]
        [InlineData("<root>/solid/")]
        public async Task Files_are_selected_by_their_path(params string[] include)
        {
            using var project = Create();
            var frameworks = Solid([.. include.Select(m => m.Replace("<root>", project.Source))]);
            using var graph = await Traverse.From(project.PathOf("main.js"), [], [], frameworks: frameworks);

            Assert.Empty(graph.Context.Messages);
            Assert.Equal(["solid/App.jsx", "solid/main.jsx"], graph.Context.JsFragments
                .Where(m => m.Value.IsOpaque)
                .Select(m => Path.GetRelativePath(project.Source, m.Key.FileName).Replace('\\', '/'))
                .Order(StringComparer.Ordinal));
        }

        [CorpusFact]
        public async Task Only_components_of_React_are_refreshed_by_it()
        {
            using var project = Create(
                ("../node_modules/react-refresh/package.json", """{"name":"react-refresh"}"""),
                ("../node_modules/react-refresh/runtime.js", "exports.register = () => {};"));
            using var graph = await Traverse.From(project.PathOf("main.js"), [], [], devServer: true, frameworks: Solid("solid"));
            Assert.True(graph.Context.ReactRefresh);

            var bundle = graph.Context.Bundles.Values.OfType<JsBundle>().First(m => m.IsPrimary);
            var code = bundle.Stringify(new OutputOptions { IsOptimizing = false, IsReloading = true });
            // One call, and the definition does not count.
            Assert.Equal(2, code.Split("$RefreshReg$(App").Length);
            Assert.Contains("react-refresh", string.Join(' ', graph.Context.Modules.Keys));
        }
    }
}
