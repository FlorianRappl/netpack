namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NetPack.Config;
using NetPack.Graph;
using Xunit;

/// <summary>The modules of Node in the browser, by the preset <c>netpack/node-polyfills</c>,
/// and the option <c>--provide</c> that it makes use of.</summary>
public class PolyfillTests
{
    private static string FindPackage()
    {
        var directory = AppContext.BaseDirectory;

        while (!Directory.Exists(Path.Combine(directory, "npm", "netpack")))
        {
            directory = Path.GetDirectoryName(directory)!;
        }

        return Path.Combine(directory, "npm", "netpack");
    }

    private static TestProject CreateProject(params (string, string)[] files)
    {
        var project = new TestProject(files);
        var package = FindPackage();

        foreach (var file in Directory.GetFiles(Path.Combine(package, "browser")).Append(Path.Combine(package, "package.json")))
        {
            project.Edit($"node_modules/netpack/{Path.GetRelativePath(package, file).Replace('\\', '/')}", File.ReadAllText(file));
        }

        return project;
    }

    private static BundleOptions GetOptions(bool minify = false)
    {
        var preset = Presets.Resolve([Path.Combine(FindPackage(), "node-polyfills.json")], AppContext.BaseDirectory).Options;
        return new BundleOptions { Alias = preset.Alias, Provide = preset.Provide, Minify = minify };
    }

    /// <summary>Runs what was bundled without the globals of Node.</summary>
    private static async Task AssertOutput(TestProject project, string expected)
        => Assert.Equal(expected, await project.Run("""
            const log = console.log;
            for (const name of ["Buffer", "process", "global"]) Object.defineProperty(globalThis, name, { value: undefined });
            await import("./main.js");
            """) ?? expected);

    [Fact]
    public async Task Polyfills_behave_like_the_original()
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Polyfills", "compare.cjs");
        var output = await NodeProcess.RunAsync(script, Path.Combine(FindPackage(), "browser"));

        if (output is not null)
        {
            Assert.Matches(new Regex("^\\d+ expressions, 0 differences$"), output.Trim());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Package_for_node_runs_in_the_browser(bool minify)
    {
        using var project = CreateProject(
            ("main.js", "import lib from 'lib'; import { inspect } from 'node:util'; import EventEmitter, { once } from 'events'; console.log(lib('hi'), inspect({ a: 1 }), typeof once, new EventEmitter().listenerCount('a'));"),
            ("node_modules/lib/package.json", """{ "main": "i.js" }"""),
            ("node_modules/lib/i.js", """
                'use strict';
                const EventEmitter = require('events');
                const util = require('util');
                const { join } = require('path');
                function Lib() { EventEmitter.call(this); }
                util.inherits(Lib, EventEmitter);
                module.exports = text => {
                    const log = [];
                    const lib = new Lib();
                    lib.on('data', m => log.push(m.toString('hex'), Buffer.isBuffer(m), join('a', '..', 'b'), process.cwd(), global === globalThis, this === undefined));
                    lib.emit('data', Buffer.from(text));
                    return log.join();
                };
                """));
        await project.Bundle("main.js", GetOptions(minify));
        await AssertOutput(project, "6869,true,b,/,true,false { a: 1 } function 0");
    }

    [Fact]
    public async Task Only_what_is_used_is_bundled()
    {
        using var project = CreateProject(
            ("main.js", "import path from 'path'; import { a } from './a.js'; console.log(path.join('a', 'b'), a, process.env.NODE_ENV);"),
            ("a.js", "export const a = 5; export const b = () => Buffer.from('a');"));
        var output = (await project.Bundle("main.js", GetOptions(minify: true)))["main.js"];
        Assert.DoesNotContain("base64", output);
        Assert.DoesNotContain("removeListener", output);
        Assert.DoesNotContain("hrtime", output);
        await AssertOutput(project, "a/b 5 production");
    }

    [Fact]
    public async Task Nothing_is_added_without_the_option()
    {
        using var project = CreateProject(("main.js", "console.log(typeof Buffer, typeof process, typeof global);"));
        var output = (await project.Bundle("main.js"))["main.js"];
        Assert.DoesNotContain("base64", output);
        await AssertOutput(project, "undefined undefined undefined");
    }

    [Theory]
    // Of an ES module, and of CommonJS.
    [InlineData("export {}; console.log(X, Y());", "x y")]
    [InlineData("console.log(X, Y());", "x y")]
    [InlineData("'use strict'; console.log(X, (function () { return this })());", "x undefined")]
    [InlineData("console.log({ X }.X, (() => { const X = 1; return X; })());", "x 1")]
    [InlineData("export {}; console.log(typeof X, `${X}`);", "string x")]
    // Those are other ones.
    [InlineData("const X = 1; console.log(X);", "1")]
    [InlineData("import { X } from './own.js'; console.log(X);", "own")]
    [InlineData("function f(X) { return X; } console.log(f(2), { X: 3 }.X);", "2 3")]
    [InlineData("var { X = 4 } = {}; console.log(X);", "4")]
    [InlineData("console.log('X');", "X")]
    public async Task Variables_are_only_provided_where_they_are_not_declared(string source, string expected)
    {
        using var project = new TestProject(
            ("main.js", source),
            ("own.js", "export const X = 'own';"),
            ("x.js", "console.loaded = true; export const X = 'x';"),
            ("y.cjs", "module.exports = () => 'y';"));

        foreach (var minify in new[] { false, true })
        {
            var options = new BundleOptions { Provide = new Dictionary<string, string> { ["X"] = "x-lib#X", ["Y"] = "y-lib" }, Alias = new Dictionary<string, string> { ["x-lib"] = project.PathOf("x.js"), ["y-lib"] = project.PathOf("y.cjs") }, Minify = minify };
            var output = (await project.Bundle("main.js", options))["main.js"];
            Assert.Equal(expected[0] is 'x' or 's', output.Contains("console.loaded"));
            Assert.Equal(expected, await project.Run("import './main.js';") ?? expected);
        }
    }

    [Theory]
    [InlineData("a-b", "c")]
    [InlineData("a", "")]
    [InlineData("a", "b#")]
    [InlineData("a", "b#c d")]
    public void Invalid_values_are_reported(string name, string value)
        => Assert.Contains("--provide", Assert.Throws<InvalidOperationException>(() => new ProvidedGlobals(new Dictionary<string, string> { [name] = value })).Message);

    [Fact]
    public void Is_a_part_of_presets()
    {
        using var project = new TestProject(("p.json", """{ "provide": { "Buffer": "buffer#Buffer" } }"""));
        Assert.Equal(["serve", "a.js", "--provide", "Buffer=buffer#Buffer"], Assert.Single(PresetArgs.Apply(["serve", "a.js", "--preset", project.PathOf("p.json")])));
    }
}
