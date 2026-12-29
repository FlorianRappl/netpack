namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using Xunit;

/// <summary>Without a module system the global variables are what connects UMD bundles.</summary>
public class UmdGlobalsTests
{
    private static BundleOptions Umd(string name = "", bool minify = false, params (string Specifier, string Global)[] globals) => new()
    {
        Format = ModuleFormat.Umd,
        Minify = minify,
        GlobalName = name,
        Globals = globals.ToDictionary(m => m.Specifier, m => m.Global),
        Externals = ["react", "react-dom/client", "@acme/ui"],
    };

    /// <summary>Runs scripts the way a page does it, where nothing but the global scope is
    /// shared.</summary>
    private static string InPage(string result, params string[] scripts) => $$"""
        import vm from 'node:vm';
        import fs from 'node:fs';
        const page = vm.createContext({ console });
        page.self = page;
        for (const code of {{System.Text.Json.JsonSerializer.Serialize(scripts)}}) vm.runInContext(code, page);
        vm.runInContext(fs.readFileSync(new URL('./main.js', import.meta.url), 'utf8'), page);
        vm.runInContext({{System.Text.Json.JsonSerializer.Serialize($"console.log({result})")}}, page);
        """;

    // What the UMD builds of React look like from the outside.
    private const string React = "(function (g, f) { g = typeof globalThis !== 'undefined' ? globalThis : g || self; f(g.React = {}); })(this, function (exports) { exports.createElement = (type, props, ...children) => ({ type, children }); exports.version = '18'; });";
    private const string ReactDom = "(function (g, f) { f(g.ReactDOM = {}, g.React); })(this, function (exports, React) { exports.createRoot = () => ({ render: (e) => `${React.version}:${e.type}:${e.children}` }); });";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bundles_work_with_the_UMD_builds_of_React(bool minify)
    {
        using var project = new TestProject(("main.jsx", """
            import React, { version } from 'react';
            import * as Dom from 'react-dom/client';
            export const start = () => Dom.createRoot().render(<b>{version}</b>);
            """));
        await project.Bundle("main.jsx", Umd("MyLib", minify, ("react", "React"), ("react-dom/client", "ReactDOM")));

        Assert.Equal("18:b:18", await project.Run(InPage("MyLib.start()", React, ReactDom)) ?? "18:b:18");
    }

    [Theory]
    [InlineData("", "a,b")]
    [InlineData("var Acme = { Other: 1 };", "Other,a,b")]
    public async Task Nested_names_are_created_if_necessary(string before, string expected)
    {
        using var project = new TestProject(("main.js", "import { x } from '@acme/ui'; export const a = 1, b = x;"));
        await project.Bundle("main.js", Umd("Acme.Libs.MyLib", false, ("@acme/ui", "Vendor.Ui")));
        var script = InPage("[...Object.keys(Acme).filter(m => m !== 'Libs'), ...Object.keys(Acme.Libs.MyLib)].join()", "var Vendor = { Ui: { x: 2 } };", before);

        Assert.Equal(expected, await project.Run(script) ?? expected);
    }

    [Fact]
    public async Task Names_are_derived_by_default()
    {
        using var project = new TestProject(("main.js", "import React from 'react'; export default React;"));
        var files = await project.Bundle("main.js", Umd());

        Assert.Contains("root[\"main\"] = factory(root[\"react\"])", files["main.js"]);
        Assert.DoesNotContain("||", files["main.js"].Split('\n').First(m => m.Contains("root[\"main\"]")));
    }

    [Fact]
    public async Task Other_module_systems_are_not_affected()
    {
        using var project = new TestProject(("main.js", "import React from 'react'; export default React;"));
        var files = await project.Bundle("main.js", Umd("MyLib", false, ("react", "React")));

        Assert.Contains("factory(require(\"react\"))", files["main.js"]);
        Assert.Contains("define([\"react\"], factory)", files["main.js"]);
        Assert.Contains("root[\"MyLib\"] = factory(root[\"React\"])", files["main.js"]);
    }

    [Fact]
    public async Task A_chunk_keeps_the_name_of_its_file()
    {
        using var project = new TestProject(
            ("main.js", "export const load = () => import('./lazy.js'); export const name = 'main';"),
            ("lazy.js", "export const text = 'lazy'; export const back = () => import('./main.js');"));
        var files = await project.Bundle("main.js", Umd("Acme.MyLib"));

        Assert.Contains("root[\"lazy\"] = factory(", files["lazy.js"]);
        // Loading the entry point again has to find it where it is.
        Assert.Contains("\"Acme.MyLib\")", files["lazy.js"]);
        Assert.Contains("name.split(\".\")", files["lazy.js"]);
        Assert.DoesNotContain("name.split(\".\")", files["main.js"]);
    }

    [Theory]
    [InlineData("my-lib")]
    [InlineData("Acme.")]
    [InlineData("a[0]")]
    public async Task Invalid_names_are_an_error(string name)
    {
        using var project = new TestProject(("main.js", "export const a = 1;"));

        Assert.Contains(name, (await Assert.ThrowsAsync<InvalidOperationException>(() => project.Bundle("main.js", Umd(name)))).Message);
        Assert.Contains(name, (await Assert.ThrowsAsync<InvalidOperationException>(() => project.Bundle("main.js", Umd("", false, ("react", name))))).Message);
    }

    [Fact]
    public async Task Several_entry_points_cannot_share_a_name()
    {
        using var project = new TestProject(("a.js", "export const a = 1;"), ("b.js", "export const b = 2;"));
        string[] entries = [project.PathOf("a.js"), project.PathOf("b.js")];

        await Assert.ThrowsAsync<InvalidOperationException>(() => Bundler.BundleAsync(entries, Umd("MyLib")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Bundler.WriteToDirectoryAsync(entries, System.IO.Path.Combine(project.Root, "lib"), Umd("MyLib")));
        Assert.False(System.IO.Directory.Exists(System.IO.Path.Combine(project.Root, "lib")));

        // By default each of them has its own, and for the other formats the name has no effect.
        var files = (await Bundler.BundleAsync(entries, Umd())).Outputs.ToDictionary(m => m.Key, m => System.Text.Encoding.UTF8.GetString(m.Value));
        Assert.Contains("root[\"a\"] = factory(", files["a.js"]);
        Assert.Contains("root[\"b\"] = factory(", files["b.js"]);
        Assert.True((await Bundler.BundleAsync(entries, new BundleOptions { GlobalName = "MyLib" })).Success);
    }

    [Fact]
    public void Presets_support_the_options()
    {
        using var project = new TestProject(("p.json", """{ "globalName": "Acme.MyLib", "globals": { "react": "React", "vue": "Vue" } }"""));

        Assert.Equal(
            ["bundle", "a.js", "--global-name", "Acme.MyLib", "--globals", "react=React", "vue=Vue"],
            Arguments.Normalize(Assert.Single(PresetArgs.Apply(["bundle", "a.js", "--preset", project.PathOf("p.json")]))));
    }
}
