namespace NetPack.Tests;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using NetPack.Graph.Bundles;
using Xunit;

/// <summary>
/// JSX that is turned into calls of a package's <c>jsx-runtime</c>. The packages used here
/// only write down how they have been called.
/// </summary>
public class AutomaticJsxTests
{
    private const string Config = """{ "compilerOptions": { "jsx": "react-jsx" } }""";

    private const string Main = "import { view } from './view'; console.log(typeof view === 'function' ? view() : view);";

    private static (string, string)[] GetPackage(string name) =>
    [
        ($"node_modules/{name}/package.json", $$"""{ "name": "{{name}}", "main": "index.js" }"""),
        ($"node_modules/{name}/index.js", "exports.createElement = (type, props, ...children) => 'createElement' + JSON.stringify([type, props, ...children]);"),
        ($"node_modules/{name}/jsx-runtime.js", $"exports.Fragment = '{name}:Fragment'; exports.jsx = (...args) => 'jsx' + JSON.stringify(args); exports.jsxs = (...args) => 'jsxs' + JSON.stringify(args);"),
        ($"node_modules/{name}/jsx-dev-runtime.js", $"exports.Fragment = '{name}:Fragment'; exports.jsxDEV = (...args) => 'jsxDEV' + JSON.stringify(args);"),
    ];

    private static TestProject CreateProject(params (string, string)[] files)
        => new([.. files, .. GetPackage("react"), .. GetPackage("preact"), .. GetPackage("@emotion/react")]);

    private static async Task AssertPrints(string? expected, TestProject project, string entry = "main.js", BundleOptions? options = null)
    {
        foreach (var minify in new[] { false, true })
        {
            await project.Bundle(entry, (options ?? new()) with { Minify = minify });

            if (await project.Run("import './main.js';") is { } output)
            {
                Assert.Equal(expected, output);
            }
        }
    }

    [Theory]
    [InlineData("<a />", """jsx["a",{}]""")]
    [InlineData("<a b=\"1\" c d={2} data-e=\"&amp;\" />", """jsx["a",{"b":"1","c":true,"d":2,"data-e":"&"}]""")]
    [InlineData("<a>text</a>", """jsx["a",{"children":"text"}]""")]
    [InlineData("<a>{1}{2}</a>", """jsxs["a",{"children":[1,2]}]""")]
    [InlineData("<a>{[1, 2]}</a>", """jsx["a",{"children":[1,2]}]""")]
    [InlineData("<a>{...[1, 2]}</a>", """jsxs["a",{"children":[1,2]}]""")]
    [InlineData("<a>{/* nothing */}</a>", """jsx["a",{}]""")]
    [InlineData("<a children={1} />", """jsx["a",{"children":1}]""")]
    [InlineData("<a key=\"k\" b={1} />", """jsx["a",{"b":1},"k"]""")]
    [InlineData("<a key=\"k\" {...{ b: 1 }} />", """jsx["a",{"b":1},"k"]""")]
    [InlineData("<a {...{ b: 1 }} key=\"k\">{1}{2}</a>", """createElement["a",{"b":1,"key":"k"},1,2]""")]
    [InlineData("<>{1}</>", """jsx["react:Fragment",{"children":1}]""")]
    [InlineData("<></>", """jsx["react:Fragment",{}]""")]
    [InlineData("<ns:a b:c=\"1\" />", """jsx["ns:a",{"b:c":"1"}]""")]
    [InlineData("<my-element />", """jsx["my-element",{}]""")]
    public async Task Calls_the_runtime(string code, string expected)
    {
        using var project = CreateProject(("main.js", Main), ("view.tsx", $"export const view = {code};"), ("tsconfig.json", Config));
        await AssertPrints(expected, project);
    }

    [Fact]
    public async Task Components_are_variables()
    {
        using var project = CreateProject(("main.js", Main), ("tsconfig.json", Config), ("view.tsx", """
            import { A } from './a';
            const lib = { B: 'lib.B' };
            class C { D = 'this.D'; view() { return <this.D><A /><lib.B /></this.D>; } }
            export const view = () => new C().view();
            """), ("a.ts", "export const A: string = 'A';"));
        await AssertPrints("""jsxs["this.D",{"children":["jsx[\"A\",{}]","jsx[\"lib.B\",{}]"]}]""", project);
    }

    [Fact]
    public async Task Names_that_exist_already_are_left_alone()
    {
        using var project = CreateProject(("main.js", Main), ("tsconfig.json", Config),
            ("view.tsx", "const _jsx = 1, __jsx = 2, _Fragment = 3; export const view = <>{_jsx + __jsx + _Fragment}</>;"));
        await AssertPrints("""jsx["react:Fragment",{"children":6}]""", project);
    }

    [Fact]
    public async Task A_CommonJS_module_stays_one()
    {
        using var project = CreateProject(("main.js", "const view = require('./view'); console.log(view);"), ("tsconfig.json", Config),
            ("view.js", "'use strict'; module.exports = <a>{1}</a>;"));
        await AssertPrints("""jsx["a",{"children":1}]""", project);
    }

    [Fact]
    public async Task Nothing_is_imported_without_need()
    {
        using var project = CreateProject(("main.js", "import './view'; import './other';"), ("tsconfig.json", Config),
            ("view.tsx", "import * as React from 'react'; console.log(<a />);"), ("other.ts", "console.log(1 as any);"));
        var files = await project.Bundle("main.js");
        // `React` is only there out of habit.
        Assert.DoesNotContain("createElement", files["main.js"]);
        Assert.DoesNotContain("jsxDEV", files["main.js"]);
    }

    [Theory]
    [InlineData("/** @jsxRuntime automatic */", null, """jsx["a",{}]""")]
    [InlineData("/** @jsxImportSource preact */", null, """jsx["a",{}]""")]
    [InlineData("/** @jsxImportSource @emotion/react */", """{ "compilerOptions": { "jsx": "react-jsx" } }""", """jsx["a",{}]""")]
    [InlineData("/** @jsxRuntime classic */ import * as React from 'react';", """{ "compilerOptions": { "jsx": "react-jsx" } }""", """createElement["a",null]""")]
    [InlineData("/** @jsx h */ const h = name => 'h:' + name;", """{ "compilerOptions": { "jsx": "react-jsx" } }""", "h:a")]
    [InlineData("import * as React from 'react';", null, """createElement["a",null]""")]
    [InlineData("import * as React from 'react';", """{ "compilerOptions": { "jsx": "react" } }""", """createElement["a",null]""")]
    [InlineData("", """{ "compilerOptions": { "jsx": "preserve", "jsxImportSource": "@emotion/react" } }""", """jsx["a",{}]""")]
    public async Task A_file_has_the_last_word(string head, string? config, string expected)
    {
        using var project = CreateProject([("main.js", Main), ("view.tsx", $"{head} export const view = <a />;"), .. config is null ? [] : new[] { ("tsconfig.json", config) }]);
        await AssertPrints(expected, project);
    }

    [Theory]
    [InlineData("@jsxImportSource preact", "preact:Fragment")]
    [InlineData("@jsxImportSource @emotion/react", "@emotion/react:Fragment")]
    [InlineData("nothing", "react:Fragment")]
    public async Task The_runtime_comes_from_the_import_source(string pragma, string expected)
    {
        using var project = CreateProject(("main.js", Main), ("view.jsx", $"/* {pragma} */ export const view = <></>;"), ("tsconfig.json", Config));
        await AssertPrints($$"""jsx["{{expected}}",{}]""", project);
    }

    [Fact]
    public async Task Preact_is_the_default_for_who_only_has_that()
    {
        using var project = CreateProject(("main.js", Main), ("view.tsx", "export const view = <></>;"), ("tsconfig.json", Config),
            ("package.json", """{ "dependencies": { "preact": "*" } }"""));
        await AssertPrints("""jsx["preact:Fragment",{}]""", project);
    }

    [Theory]
    [InlineData("./tsconfig.base.json", "tsconfig.base.json")]
    [InlineData("./tsconfig.base", "tsconfig.base.json")]
    [InlineData("@tsconfig/some", "node_modules/@tsconfig/some/tsconfig.json")]
    [InlineData("@tsconfig/some/other.json", "node_modules/@tsconfig/some/other.json")]
    public async Task The_options_may_be_inherited(string name, string file)
    {
        using var project = CreateProject(("main.js", Main), ("view.tsx", "export const view = <></>;"),
            ("tsconfig.json", $$"""{ "extends": "{{name}}", "compilerOptions": { "jsxImportSource": "preact", /* comment */ } }"""),
            (file, """{ "extends": "./missing", "compilerOptions": { "jsx": "react-jsx", "jsxImportSource": "react" } }"""));
        await AssertPrints("""jsx["preact:Fragment",{}]""", project);
    }

    [Fact]
    public async Task The_options_may_be_those_of_a_referenced_project()
    {
        // The structure that `npm create vite` sets up.
        using var project = CreateProject(("main.js", Main), ("view.tsx", "export const view = <></>;"),
            ("tsconfig.json", """{ "files": [], "references": [{ "path": "./tsconfig.node.json" }, { "path": "./tsconfig.app.json" }] }"""),
            ("tsconfig.node.json", """{ "compilerOptions": { "target": "ES2023" } }"""),
            ("tsconfig.app.json", """{ "compilerOptions": { "jsx": "react-jsx" } }"""));
        await AssertPrints("""jsx["react:Fragment",{}]""", project);
    }

    [Fact]
    public void Inheriting_from_itself_ends()
    {
        using var project = new TestProject(("tsconfig.json", """{ "extends": ["./b.json", "./c.json"], "compilerOptions": { "jsx": "react-jsx" } }"""),
            ("b.json", """{ "extends": "./tsconfig.json", "compilerOptions": { "jsx": "react", "jsxFactory": "b", "target": "es2020" } }"""),
            ("c.json", """{ "extends": "./c.json", "compilerOptions": { "jsxFactory": "c", "experimentalDecorators": true } }"""));
        var options = TsConfigOptions.Load(project.PathOf("tsconfig.json"));

        Assert.Equal("react-jsx", options.Jsx);
        Assert.Equal("c", options.JsxFactory);
        Assert.True(options.HasLegacyDecorators);
        Assert.False(options.DefinesFields);
    }

    [Fact]
    public async Task The_development_runtime_gets_the_position()
    {
        using var project = CreateProject(("main.js", Main), ("tsconfig.json", """{ "compilerOptions": { "jsx": "react-jsxdev" } }"""),
            ("view.tsx", "export const view =\n  <a key=\"k\">{1}{2}</a>;"));
        using var graph = await Traverse.From(project.PathOf("main.js"), [], [], mode: "development", quiet: true);
        var output = graph.Context.Bundles.Values.OfType<JsBundle>().First(b => b.IsPrimary).Stringify(new OutputOptions { IsOptimizing = false, IsReloading = false });
        Directory.CreateDirectory(project.PathOf("out"));
        project.Edit("out/main.mjs", output);

        if (await NodeProcess.RunAsync(project.PathOf("out/main.mjs")) is { } printed)
        {
            Assert.Equal("""jsxDEV["a",{"children":[1,2]},"k",true,{"fileName":"view.tsx","lineNumber":2,"columnNumber":3}]""", printed);
        }

        // React does not provide it in production.
        await AssertPrints("""jsxs["a",{"children":[1,2]},"k"]""", project);
    }

    [Fact]
    public async Task An_external_runtime_is_imported()
    {
        using var project = CreateProject(("main.js", Main), ("tsconfig.json", Config), ("view.tsx", "export const view = <a />;"));
        var files = await project.Bundle("main.js", new BundleOptions { Externals = ["react/jsx-runtime"] });
        Assert.Contains("from \"react/jsx-runtime\"", files["main.js"]);
    }

    [Fact]
    public async Task A_new_configuration_is_noticed()
    {
        using var project = CreateProject(("main.js", Main), ("tsconfig.json", Config), ("view.tsx", "/* */ export const view = <a />;"));
        var cache = new BuildCache();
        Assert.Contains("jsx-runtime", await Build());
        project.Edit("tsconfig.json", """{ "compilerOptions": { "jsx": "react-jsx", "jsxImportSource": "preact" } }""");
        Assert.Contains("preact/jsx-runtime", await Build());

        async Task<string> Build()
        {
            using var graph = await Traverse.From(project.PathOf("main.js"), [], [], buildCache: cache, quiet: true);
            return string.Join('\n', graph.Context.Modules.Keys.Select(m => m.Replace('\\', '/')));
        }
    }
}
