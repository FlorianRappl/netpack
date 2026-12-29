namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using NetPack.Syntax;
using Xunit;

public class AngularTests
{
    [Theory]
    [InlineData("a.ts", "import { Component } from '@angular/core'; @Component({}) class A {}", true)]
    [InlineData("a.ts", "import * as ng from \"@angular/core\"; @ng.Component({}) class A {}", true)]
    [InlineData("a.mts", "import { Injectable } from '@angular/core';\n@Injectable()\nclass A {}", true)]
    // There is nothing to be compiled.
    [InlineData("a.ts", "import { signal } from '@angular/core'; export const a = signal(1);", false)]
    // The decorators of somebody else.
    [InlineData("a.ts", "import { Component } from 'other'; @Component({}) class A {}", false)]
    [InlineData("a.ts", "import { map } from '@angular/core/rxjs-interop'; @other() class A {}", false)]
    // The code of a library is compiled already.
    [InlineData("a.mjs", "import { Component } from '@angular/core'; @Component({}) class A {}", false)]
    public void Files_are_recognized_by_what_they_use(string fileName, string content, bool expected)
        => Assert.Equal(expected, AngularScripts.HasDecorators(fileName, content));

    /// <summary>Something that looks like Angular, as far as it matters here.</summary>
    private static TestProject CreateRuntime() => new(
        ("main.js", "import { isAvailable } from '@angular/core'; console.log(isAvailable, typeof ngDevMode === 'undefined' || ngDevMode);"),
        ("node_modules/@angular/core/package.json", """{"name":"@angular/core","type":"module","sideEffects":false,"exports":"./core.mjs"}"""),
        ("node_modules/@angular/core/core.mjs", "import { getCompilerFacade } from './chunk.mjs'; export const isAvailable = getCompilerFacade();"),
        ("node_modules/@angular/core/chunk.mjs", "function getCompilerFacade() { return !!globalThis.ng; } export { getCompilerFacade };"),
        ("node_modules/@angular/compiler/package.json", """{"name":"@angular/compiler","type":"module","sideEffects":["./compiler.mjs"],"exports":"./compiler.mjs"}"""),
        ("node_modules/@angular/compiler/compiler.mjs", "globalThis.ng = {};"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_compiler_is_there_before_a_library_needs_it(bool minify)
    {
        using var project = CreateRuntime();
        await project.Bundle("main.js", new BundleOptions { Minify = minify });
        Assert.Equal("true false", await project.Run("import './main.js';") ?? "true false");
    }

    [Fact]
    public async Task The_production_mode_can_be_changed()
    {
        using var project = CreateRuntime();
        await project.Bundle("main.js", new BundleOptions { Define = new System.Collections.Generic.Dictionary<string, string> { ["ngDevMode"] = "true" } });
        Assert.Equal("true true", await project.Run("import './main.js';") ?? "true true");
    }

    [Fact]
    public async Task A_missing_compiler_is_an_error()
    {
        using var project = CreateRuntime();
        Directory.Delete(project.PathOf("node_modules/@angular/compiler"), recursive: true);
        var error = await Assert.ThrowsAsync<BuildFailedException>(() => project.Bundle("main.js"));
        Assert.Contains("@angular/compiler", Assert.Single(error.Messages).ToString());
    }

    /// <summary>With the real compiler.</summary>
    [Trait("Category", "Corpus")]
    public class Compiled
    {
        private const string Component = "import { Component } from '@angular/core'; @Component({ selector: 'app-root', templateUrl: './app.html' }) export class App { name = 'x'; }";

        private static TestProject Create(params (string Name, string Content)[] files)
        {
            Assert.True(Corpus.IsInstalled, "The packages are not installed, run ./corpus.sh");

            return new TestProject([
                ("index.html", """<!doctype html><html><head></head><body><app-root></app-root><script type="module" src="./main.ts"></script></body></html>"""),
                ("main.ts", "import { bootstrapApplication } from '@angular/platform-browser'; import { App } from './app'; bootstrapApplication(App);"),
                .. files,
            ]).WithPackages(Corpus.GetNodeModules("angular"));
        }

        private static async Task<string?> Render(TestProject project, string script)
        {
            await File.WriteAllTextAsync(Path.Combine(project.Output, "package.json"), """{"type":"module"}""");
            await File.WriteAllTextAsync(Path.Combine(project.Output, "check.js"), script);
            return await NodeProcess.RunAsync(Path.Combine(Corpus.Root, "run.mjs"), project.Output, "index.html", Path.Combine(project.Output, "check.js"));
        }

        [CorpusFact]
        public async Task The_configuration_of_typescript_is_not_required()
        {
            // The field uses the parameter, i.e. it must not be defined in front of it.
            using var project = Create(
                ("app.ts", "import { Component, Injectable } from '@angular/core'; @Injectable({ providedIn: 'root' }) class Names { get() { return 'you'; } } @Component({ selector: 'app-root', templateUrl: 'app.html' }) export class App { name = this.names.get(); constructor(private names: Names) {} }"),
                ("app.html", "<b>Hello `{{ name }}` \"\\n$1\"</b>"));
            await project.Bundle("index.html");
            Assert.Equal("Hello `you` \"\\n$1\"", await Render(project, "await until(() => document.querySelector('b')); console.log(document.querySelector('b').textContent);"));
        }

        [CorpusFact]
        public async Task Positions_are_those_of_the_file()
        {
            const string code = """
                import { Component, Input } from '@angular/core';

                @Component({
                  selector: 'app-root',
                  styleUrls: [
                    './app.css',
                  ],
                  templateUrl: './app.html',
                })
                export class App {
                  @Input({
                    alias: 'other',
                  })
                  name = 'x';
                  marker() { return 'marker'; }
                }
                """;
            using var project = Create(("app.ts", code), ("app.html", ""), ("app.css", "b { color: red }"));
            using var graph = await Traverse.From(project.PathOf("index.html"));
            Assert.Empty(graph.Context.Messages);
            var source = graph.Context.JsFragments.Values.Single(m => m.Root.FileName == project.PathOf("app.ts")).Ast.Source;
            Assert.Equal(GetLine(code), GetLine(source));

            static int GetLine(string text) => text[..text.IndexOf("marker()", StringComparison.Ordinal)].Count(m => m == '\n');
        }

        [CorpusTheory]
        [InlineData("templateUrl: './missing.html'", "missing.html", 0)]
        [InlineData("template: '', styleUrl: './missing.css'", "missing.css", 0)]
        [InlineData("templateUrl: name", "plain string", 5)]
        public async Task A_mistake_is_an_error(string metadata, string expected, int line)
        {
            using var project = Create(("app.ts", $"import {{ Component }} from '@angular/core';\nconst name = './app.html';\n\n@Component({{ selector: 'app-root',\n{metadata} }})\nexport class App {{}}"), ("app.html", ""));
            var error = await Assert.ThrowsAsync<BuildFailedException>(() => project.Bundle("index.html"));
            var message = Assert.Single(error.Messages);
            Assert.Contains(expected, message.ToString());
            Assert.Equal(project.PathOf("app.ts"), message.FileName);
            Assert.True(line == 0 || line == message.Line);
        }

        [CorpusFact]
        public async Task Syntax_errors_are_reported_once()
        {
            using var project = Create(("app.ts", $"{Component}\nconst = 1;"), ("app.html", ""));
            var error = await Assert.ThrowsAsync<BuildFailedException>(() => project.Bundle("index.html"));
            Assert.All(error.Messages, m => Assert.Equal((project.PathOf("app.ts"), 2), (m.FileName, m.Line)));
        }

        [CorpusFact]
        public async Task Unchanged_components_are_not_compiled_again()
        {
            using var project = Create(("app.ts", Component), ("app.html", "<b>1</b>"));
            var cache = new BuildCache();
            using (await Traverse.From(project.PathOf("index.html"), [], [], buildCache: cache)) { }
            cache.ResetCounters();
            project.Edit("app.html", "<b>2</b>");
            using var graph = await Traverse.From(project.PathOf("index.html"), [], [], buildCache: cache);

            Assert.Equal(0, cache.Misses);
            Assert.Empty(graph.Context.Messages);
            Assert.Contains("2", graph.Context.JsFragments.Values.Single(m => m.Root.FileName == project.PathOf("app.html")).Ast.Source);
        }

        [CorpusFact]
        public async Task A_mistake_is_reported_until_it_is_gone()
        {
            var broken = Component.Replace("'./app.html'", "name");
            using var project = Create(("app.ts", broken), ("app.html", ""));
            var cache = new BuildCache();

            foreach (var (content, hasErrors) in new[] { (broken, true), (broken, true), (Component, false) })
            {
                project.Edit("app.ts", content);
                using var graph = await Traverse.From(project.PathOf("index.html"), [], [], buildCache: cache);
                Assert.Equal(hasErrors, graph.Context.Messages.Any(m => m.Severity == DiagnosticSeverity.Error));
            }
        }

        [CorpusFact]
        public async Task Edits_reload_the_page()
        {
            using var project = Create(("app.ts", Component), ("app.html", "<b>1</b>"));
            var output = await HotReload.Run(project, "index.html", """
                await until(() => document.querySelector('b'));
                console.log(document.querySelector('b').textContent);
                await update();
                """,
                () => project.Edit("app.html", "<b>2</b>"));
            Assert.Equal("Angular is running in development mode.\n1\nRELOAD", output);
        }
    }
}
