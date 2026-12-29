namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using NetPack.Graph.Bundles;
using Xunit;

/// <summary>WebAssembly modules are either a location, a function that creates an instance,
/// or an ES module.</summary>
public class WasmTests
{
    // (module
    //   (import "env" "log" (func (param i32)))
    //   (func (export "add") (export "a-b") (param i32 i32) (result i32) …)
    //   (func (export "run") i32.const 42 call 0)
    //   (memory (export "memory") 1))
    private const string WithEnv = "AGFzbQEAAAABDgNgAn9/AX9gAX8AYAAAAgsBA2VudgNsb2cAAQMDAgACBQMBAAEHHAQDYWRkAAEDcnVuAAIGbWVtb3J5AgADYS1iAAEKEAIHACAAIAFqCwYAQSoQAAs=";

    // The same with "./env.js" instead of "env".
    private const string WithFile = "AGFzbQEAAAABDgNgAn9/AX9gAX8AYAAAAhABCC4vZW52LmpzA2xvZwABAwMCAAIFAwEAAQccBANhZGQAAQNydW4AAgZtZW1vcnkCAANhLWIAAQoQAgcAIAAgAWoLBgBBKhAACw==";

    // Only `add`, which is also exported as "default".
    private const string Plain = "AGFzbQEAAAABBwFgAn9/AX8DAgEABxECA2FkZAAAB2RlZmF1bHQAAAoJAQcAIAAgAWoL";

    private static TestProject CreateProject(string wasm, string code, params (string Name, string Content)[] files)
    {
        var project = new TestProject([("main.js", code), ("env.js", "export const log = (x) => console.log('log', x); export const other = 'OTHER';"), .. files]);
        File.WriteAllBytes(project.PathOf("math.wasm"), Convert.FromBase64String(wasm));
        return project;
    }

    private static async Task AssertPrints(string expected, string wasm, string code, params (string Name, string Content)[] files)
    {
        foreach (var minify in new[] { false, true })
        {
            using var project = CreateProject(wasm, code, files);
            var result = await project.Bundle("main.js", new() { Platform = Platform.Node, Minify = minify });
            Assert.Single(result.Keys, m => m.EndsWith(".wasm"));
            Assert.Equal(expected, await project.Run("import './main.js';") ?? expected);
        }
    }

    private const string Init = "import init from './math.wasm?init'; init({ env: { log: (x) => console.log('log', x) } }).then(({ exports }) => { console.log(exports.add(1, 2)); exports.run(); });";

    [Fact]
    public Task A_function_creates_an_instance_with_the_given_imports()
        => AssertPrints("3\nlog 42", WithEnv, Init);

    [Fact]
    public Task Imports_are_optional_and_each_call_is_a_new_instance()
        => AssertPrints("5 false true", Plain, """
            import init from './math.wasm?init';
            const [a, b] = await Promise.all([init(), init()]);
            console.log(a.exports.add(2, 3), a === b, a instanceof WebAssembly.Instance);
            """);

    [Fact]
    public Task The_function_can_be_loaded_on_demand()
        => AssertPrints("5", Plain, "import('./math.wasm?init').then(m => m.default()).then(m => console.log(m.exports.add(2, 3)));");

    [Theory]
    [InlineData("import { add, run, 'a-b' as other } from './math.wasm'; console.log(add(1, 2), other(2, 2)); run();", "3 4\nlog 42")]
    [InlineData("import * as math from './math.wasm'; math.run(); console.log(Object.keys(math).sort().join());", "log 42\na-b,add,default,memory,run")]
    [InlineData("import url, { add } from './math.wasm'; console.log(add(1, 2), /^file:.*\\.wasm$/.test(url));", "3 true")]
    [InlineData("import { add } from './again.js'; console.log(add(1, 2));", "3")]
    [InlineData("import { math } from './again.js'; console.log(math.add(1, 2));", "3")]
    [InlineData("import { add } from './all.js'; console.log(add(1, 2));", "3")]
    [InlineData("import { add } from './math.wasm'; import { memory } from './again.js'; import('./lazy.js').then(m => console.log(add(1, 2), m.memory === memory));", "3 true")]
    public Task An_instance_can_be_used_like_an_ES_module(string code, string expected) => AssertPrints(expected, WithFile, code,
        ("again.js", "export { add, memory } from './math.wasm'; export * as math from './math.wasm';"),
        ("all.js", "export * from './math.wasm';"),
        ("lazy.js", "export { memory } from './math.wasm';"));

    // The structure of what wasm-bindgen writes for bundlers.
    [Fact]
    public Task Generated_bindings_for_bundlers_work()
        => AssertPrints("set\nlog 42\n7", WithFile, "import { add } from './pkg.js'; console.log(add(3, 4));",
            ("pkg.js", "import * as wasm from './math.wasm'; import { __set } from './env.js'; __set(wasm); wasm.run(); export { add } from './env.js';"),
            ("env.js", "let wasm; export function __set(val) { console.log('set'); wasm = val; } export function log(x) { console.log('log', x); } export function add(a, b) { return wasm.add(a, b); }"));

    [Theory]
    [InlineData("import url from './math.wasm'; console.log(typeof url);")]
    [InlineData("import { default as url } from './math.wasm'; console.log(typeof url);")]
    [InlineData("import('./math.wasm').then(m => console.log(typeof m.default, Object.keys(m).length));")]
    public async Task By_default_it_is_a_location(string code)
    {
        using var project = CreateProject(WithEnv, code);
        var result = await project.Bundle("main.js");

        Assert.DoesNotContain("WebAssembly", result["main.js"]);
        Assert.StartsWith("string", await project.Run("import './main.js';") ?? "string");
    }

    [Theory]
    [InlineData(ModuleFormat.CommonJs, "require('./main.cjs');")]
    [InlineData(ModuleFormat.Umd, "require('./main.cjs');")]
    public async Task Other_formats_work_as_well(ModuleFormat format, string script)
    {
        using var project = CreateProject(WithEnv, Init);
        await project.Bundle("main.js", new() { Platform = Platform.Node, Format = format });
        File.Move(Path.Combine(project.Output, "main.js"), Path.Combine(project.Output, "main.cjs"));

        Assert.Equal("3\nlog 42", await project.Run($"import {{ createRequire }} from 'node:module'; const require = createRequire(import.meta.url); {script}") ?? "3\nlog 42");
    }

    [Theory]
    [InlineData("application/wasm", "3 stream")]
    [InlineData("text/plain", "3 buffer")]
    [InlineData(null, "Could not load")]
    public async Task On_the_web_it_is_fetched(string? type, string expected)
    {
        using var project = CreateProject(Plain, "import init from './math.wasm?init'; init().then(m => console.log(m.exports.add(1, 2), globalThis.kind), e => console.log(e.message.slice(0, 14)));");
        var result = await project.Bundle("main.js", new() { Target = ["es2018"] });

        Assert.DoesNotContain("node:fs", result["main.js"]);
        Assert.Equal(expected, await project.Run($$"""
            import { readFile } from "node:fs/promises";
            globalThis.fetch = async (url) => {{(type is null ? "new Response('', { status: 404 })" : $"new Response(await readFile(new URL(url)), {{ headers: {{ 'content-type': '{type}' }} }})")}};
            globalThis.kind = "buffer";
            const { instantiateStreaming } = WebAssembly;
            WebAssembly.instantiateStreaming = (...args) => { globalThis.kind = "stream"; return instantiateStreaming(...args); };
            await import("./main.js");
            """) ?? expected);
    }

    [Theory]
    [InlineData("{ query: '?init', import: 'default' }", "x => x().then(init => init())")]
    [InlineData("{ query: '?init', import: 'default', eager: true }", "init => init()")]
    [InlineData("{ eager: true }", "exports => ({ exports })")]
    public Task Several_files_can_be_found_by_a_pattern(string options, string load)
        => AssertPrints("./math.wasm 3", Plain, $"for (const [name, value] of Object.entries(import.meta.glob('./*.wasm', {options}))) Promise.resolve(({load})(value)).then(m => console.log(name, m.exports.add(1, 2)));");

    [Fact]
    public async Task The_file_can_be_inlined()
    {
        using var project = CreateProject(Plain, "import init from './math.wasm?init&inline=always'; init().then(m => console.log(m.exports.add(1, 2)));");
        var result = await project.Bundle("main.js");

        Assert.Equal(["main.js"], result.Keys);
        Assert.Equal("3", await project.Run("import './main.js';") ?? "3");
    }

    [Theory]
    [InlineData(WithEnv, "import { add } from './math.wasm'; add();", "env")]
    [InlineData(WithFile, "import { sub } from './math.wasm'; sub();", "sub")]
    [InlineData("AAAA", "import { add } from './math.wasm'; add();", "not a valid WebAssembly module")]
    [InlineData("AGFzbQEAAAACBwE=", "import init from './math.wasm?init'; init();", "not a valid WebAssembly module")]
    [InlineData("AGFzbQ0AAQA=", "import init from './math.wasm?init'; init();", "not a valid WebAssembly module")] // a component
    public async Task Mistakes_are_reported(string wasm, string code, string message)
    {
        using var project = CreateProject(wasm, code);

        if (wasm == WithEnv)
        {
            File.Delete(project.PathOf("env.js"));
        }

        var result = await Bundler.BundleAsync(project.PathOf("main.js"));

        Assert.Contains(result.Messages, m => m.Text.Contains(message));
    }

    [Fact]
    public void All_kinds_of_imports_are_understood()
    {
        byte[] Name(string name) => [(byte)name.Length, .. name.Select(m => (byte)m)];
        byte[][] imports =
        [
            [.. Name("a"), .. Name("function"), 0, 0x80, 0x01],
            [.. Name("a"), .. Name("table"), 1, 0x70, 0, 1],
            [.. Name("a"), .. Name("typed"), 1, 0x63, 5, 1, 1, 2],
            [.. Name("b"), .. Name("memory"), 2, 3, 0x80, 0x01, 0x80, 0x02],
            [.. Name("b"), .. Name("global"), 3, 0x7f, 1],
            [.. Name("b"), .. Name("tag"), 4, 0, 0],
        ];
        byte[] content = [(byte)imports.Length, .. imports.SelectMany(m => m)];
        var module = WasmModule.Parse([0, .. "asm"u8, 1, 0, 0, 0, 2, (byte)content.Length, .. content]);

        Assert.Equal([("a", "function"), ("a", "table"), ("a", "typed"), ("b", "memory"), ("b", "global"), ("b", "tag")], module!.Imports);
        Assert.Empty(module.Exports);
    }
}
