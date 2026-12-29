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
        };
    }

    /// <summary>Running out of stack would end the whole process, so there is no such thing
    /// as a graceful failure here.</summary>
    [Theory]
    [MemberData(nameof(DeepSources))]
    public async Task Deep_code_can_be_bundled(string name, string source)
    {
        var file = name switch { "jsx" => "main.jsx", "types" => "main.ts", _ => "main.js" };

        foreach (var options in new[] { new BundleOptions(), new BundleOptions { Minify = true, SourceMaps = SourceMapMode.Linked } })
        {
            using var project = new TestProject((file, source));
            Assert.NotEmpty((await project.Bundle(file, options))["main.js"]);
        }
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
        var output = "";
        var thread = new Thread(() =>
        {
            var file = name == "types" ? "main.ts" : "main.jsx";
            var module = Parser.ParseModule(source, file, new ParserOptions { Tolerant = true, Jsx = name != "types", TypeScript = name == "types" });
            TreeShaker.Shake(module, UsedExports.Everything());
            new Mangler().Process(module);
            output = JsPrinter.Print(module, PrinterOptions.Compact);
        }, 512 * 1024);

        thread.Start();
        thread.Join();
        Assert.NotEmpty(output);
    }

    [Fact]
    public void An_error_on_another_stack_arrives()
    {
        Assert.Equal(3, StackGuard.Continue(() => 3));
        var error = Assert.Throws<InvalidOperationException>(() => StackGuard.Continue<int>(() => throw new InvalidOperationException("inner")));
        Assert.Equal("inner", error.Message);
    }
}
