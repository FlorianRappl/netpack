namespace NetPack.Tests;

using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Syntax;
using NetPack.Syntax.Minifier;
using NetPack.Syntax.Optimizer;
using NetPack.Syntax.Printer;
using Xunit;

/// <summary>
/// Regression coverage for deep, left-associative operator chains
/// (<c>a + b + c + …</c>). These nest thousands deep on the left, so any
/// recursive-descent AST pass that walks <c>Left</c> per level would overflow the
/// stack; <see cref="NetPack.Syntax.Ast.AstRewriter"/> walks the spine iteratively
/// instead.
/// </summary>
public class DeepExpressionTests
{
    private static string Dir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netpack-deep-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [InlineData(2000)]
    public async Task Deep_binary_chain_traverses_without_stack_overflow(int terms)
    {
        var dir = Dir();

        try
        {
            var chain = string.Join(" + ", Enumerable.Range(0, terms));
            await File.WriteAllTextAsync(Path.Combine(dir, "package.json"), "{}");
            await File.WriteAllTextAsync(Path.Combine(dir, "main.js"), $"export const total = {chain};");

            // The dependency visitor (a JsVisitor : AstRewriter) walks this module's
            // AST during traversal — the exact path that used to overflow.
            using var graph = await Traverse.From(Path.Combine(dir, "main.js"));

            Assert.True(graph.Context.Modules.Count > 0);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(2000)]
    public async Task Deep_logical_chain_traverses_without_stack_overflow(int terms)
    {
        var dir = Dir();

        try
        {
            var chain = string.Join(" && ", Enumerable.Range(0, terms).Select(i => $"v{i}"));
            await File.WriteAllTextAsync(Path.Combine(dir, "package.json"), "{}");
            await File.WriteAllTextAsync(Path.Combine(dir, "main.js"),
                $"const v0 = 1;\n{string.Join("\n", Enumerable.Range(1, terms - 1).Select(i => $"const v{i} = {i};"))}\nexport const all = {chain};");

            using var graph = await Traverse.From(Path.Combine(dir, "main.js"));

            Assert.True(graph.Context.Modules.Count > 0);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    public static TheoryData<string, string> DeepSources()
    {
        const int size = 20_000;
        static string Nest(string open, string inner, string close, int count = 3000) => string.Concat(Enumerable.Repeat(open, count)) + inner + string.Concat(Enumerable.Repeat(close, count));
        string Join(string separator, string item, int count = size) => string.Join(separator, Enumerable.Repeat(item, count));

        return new()
        {
            { "plus", $"const a = 1; export const x = {Join("+", "a")};" },
            { "and", $"const a = 1; export const x = {Join("&&", "a")};" },
            { "nullish", $"const a = null; export const x = {Join("??", "a")};" },
            { "comma", $"let a = 1; {Join(",", "a++")}; export {{ a }};" },
            { "calls", $"const o = {{ f() {{ return o; }} }}; export const x = o{string.Concat(Enumerable.Repeat(".f()", size))};" },
            { "else-if", $"const a = 1; {string.Join(" else ", Enumerable.Range(0, 3000).Select(i => $"if (a === {i}) console.log({i});"))}" },
            { "conditional", $"const a = 1; export const x = {string.Concat(Enumerable.Range(0, 5000).Select(i => $"a === {i} ? {i} : "))} 0;" },
            { "nested", $"export const x = {new string('[', 5000)}1{new string(']', 5000)};" },
            { "parentheses", $"export const x = {new string('(', 5000)}1{new string(')', 5000)};" },
            { "unary", $"export const x = {string.Concat(Enumerable.Repeat("- ", 5000))}1;" },
            { "functions", $"export const x = {string.Concat(Enumerable.Repeat("() => ", 5000))}1;" },
            { "blocks", $"{new string('{', 5000)}{new string('}', 5000)}" },
            { "jsx", $"const React = {{ createElement() {{}} }}; export const x = {string.Concat(Enumerable.Repeat("<a>", 3000))}{string.Concat(Enumerable.Repeat("</a>", 3000))};" },
            { "types", $"export let x: {string.Concat(Enumerable.Repeat("Array<", 3000))}1{string.Concat(Enumerable.Repeat(">", 3000))}; let y: {string.Concat(Enumerable.Repeat("(", 3000))}1{string.Concat(Enumerable.Repeat(")", 3000))};" },
            { "patterns", $"const {Nest("[", "a", "]")} = globalThis.a, {Nest("{ b: ", "b", " }")} = globalThis.b; let c; {Nest("[", "c", "]")} = a; for (const {Nest("[", "d", "]")} of b) c(d); export const x = ({Nest("[", "e", "]")}) => e;" },
            { "new", $"const a = globalThis.a; export const x = {Nest("new ", "a", "()")};" },
            { "classes", $"export const x = {Nest("class extends ", "Object", " {}")};" },
            { "power", $"const a = 1; export const x = {Join(" ** ", "a", 5000)};" },
            { "conditions", $"if ({Nest("(false || ", "true", ")")}) console.log(1); if ({Nest("!", "0", "")}) console.log(2);" },
            { "returns", $"export function f(a) {{ {Nest("if (a) return 1; else ", "", "", 8000)} return 2; console.log(3); }}" },
            { "require", $"export const x = [require('./main.js' + {Join(" + ", "''", 5000)}), require({Nest("('' + ", "'./main.js'", ")")})];" },
            { "worker", $"new Worker({Nest("(", "new URL('./main.js', import.meta.url)", ")")});" },
            { "optional", $"const a = globalThis; export const x = {Nest("(", "a", "?.b)()", 1500)};" },
            { "jsx names", $"const React = {{ createElement() {{}} }}, A = globalThis; export const x = <A{Nest(".b", "", "")} />;" },
            { "type templates", $"type A = {Nest("`${", "1", "}`")}; export const x: A = null;" },
            { "namespaces", $"namespace A{Nest(".B", "", "")} {{ export const x = 1; }} export {{ A }};" },
            { "enums", $"export enum E {{ A = {Join(" + ", "1", 5000)}, B = {Nest("- ", "1", "")}, C = {Nest("`${", "'c'", "}`")}, D = globalThis{Nest(".d", "", "")} }}" },
            { "decorators", $"{Nest("@", "d", "")} class A {{ }}" },
        };
    }

    private static string GetFileName(string name) => name switch
    {
        "jsx" or "jsx names" => "main.jsx",
        "types" or "type templates" or "namespaces" or "enums" or "decorators" => "main.ts",
        _ => "main.js",
    };

    /// <summary>Running out of stack would end the whole process, so there is no such thing
    /// as a graceful failure here.</summary>
    [Theory]
    [MemberData(nameof(DeepSources))]
    public async Task Deep_code_can_be_bundled(string name, string source)
    {
        var file = GetFileName(name);

        // These have functions of their own for older targets.
        var target = name is "classes" or "optional" or "patterns" or "power" ? new[] { "es2018" } : null;

        foreach (var options in new BundleOptions[] { new() { Target = target }, new() { Minify = true, SourceMaps = SourceMapMode.Linked } })
        {
            using var project = new TestProject((file, source));

            if (name == "decorators")
            {
                // An error in the source is one that can be told.
                Assert.NotEmpty((await Bundler.BundleAsync(project.PathOf(file), options)).Messages);
                continue;
            }

            Assert.NotEmpty((await project.Bundle(file, options))["main.js"]);
        }
    }

    public static TheoryData<string, string> DeepComponents()
    {
        static string Nest(string open, string inner, string close) => string.Concat(Enumerable.Repeat(open, 1000)) + inner + string.Concat(Enumerable.Repeat(close, 1000));

        return new()
        {
            { "elements.astro", Nest("<div><>", "a", "</></div>") },
            { "elements.vue", $"<template>{Nest("<div><b v-if=\"a\"><slot>", "a", "</slot></b></div>")}</template>" },
            { "expressions.vue", $"<template><i :a=\"{Nest("[", "b", "]")}\" :b=\"{Nest("!", "b", "")}\" @c=\"{Nest("a = ", "1", "")}\" /></template>" },
            { "types.vue", $"<template><i /></template><script setup lang=\"ts\">defineProps<{Nest("Partial<", $"{{ a: {Nest("(", "string", ")")}, b: {Nest("keyof ", "string", "")}, c: {Nest("- ", "1", "")}, d: {Nest("{ e: ", "1", " }")} }}", ">")}>();</script>" },
        };
    }

    [Theory]
    [MemberData(nameof(DeepComponents))]
    public async Task Deep_components_can_be_bundled(string file, string content)
    {
        using var project = new TestProject(("main.js", $"import component from './{file}'; console.log(component);"), (file, content));
        var result = await Bundler.BundleAsync(project.PathOf("main.js"), new BundleOptions { Externals = ["vue"] });

        Assert.Empty(result.Messages);
        Assert.NotEmpty(result.Outputs["main.js"]);
    }

    /// <summary>The names of a module may come from another one, and so on.</summary>
    [Fact]
    public async Task Long_chains_of_modules_can_be_bundled()
    {
        const int scripts = 1500;
        const int sheets = 300;
        using var project = new TestProject([
            ("main.js", "import './0.css'; import * as all from './0.js'; import { x } from './0.js'; export * from './0.js'; console.log(all, x);"),
            .. Enumerable.Range(0, scripts).Select(i => ($"{i}.js", $"export * from './{i + 1}.js';")),
            ($"{scripts}.js", "export let x = 1; export const next = () => { x++; };"),
            .. Enumerable.Range(0, sheets).Select(i => ($"{i}.css", $"@import './{i + 1}.css' screen;")),
            ($"{sheets}.css", "a { color: red }"),
        ]);
        var files = await project.Bundle("main.js");

        Assert.Contains("x++", files["main.js"]);
    }

    /// <summary>
    /// The size of a stack depends on the system: a pass without a check may get along with
    /// the 8 MB of Linux, and end the process on macOS. So the size is a fixed one here.
    /// </summary>
    [Theory]
    [MemberData(nameof(DeepSources))]
    [InlineData("jsx", "export const x = <a>{[<b />]}{NESTED}</a>;")]
    public void Deep_code_needs_little_stack(string name, string source)
    {
        // Elements, fragments, and attributes take different ways through the passes.
        source = source.Replace("{NESTED}", string.Concat(Enumerable.Repeat("<><i j={1}>", 1500)) + string.Concat(Enumerable.Repeat("</i></>", 1500)));
        string? output = null;
        var thread = new Thread(() =>
        {
            var file = GetFileName(name);
            var isTypeScript = file.EndsWith(".ts", StringComparison.Ordinal);
            var module = Parser.ParseModule(source, file, new ParserOptions { Tolerant = true, Jsx = !isTypeScript, TypeScript = isTypeScript });
            DeadCodeRemover.Remove(module);
            TreeShaker.Shake(module, UsedExports.Everything());
            new Mangler().Process(module);
            output = JsPrinter.Print(module, PrinterOptions.Compact);
        }, 512 * 1024);

        thread.Start();
        thread.Join();
        Assert.NotNull(output);
    }

    [Fact]
    public void An_error_on_another_stack_arrives()
    {
        Assert.Equal(3, StackGuard.Continue(() => 3));
        var error = Assert.Throws<InvalidOperationException>(() => StackGuard.Continue<int>(() => throw new InvalidOperationException("inner")));
        Assert.Equal("inner", error.Message);
    }
}
