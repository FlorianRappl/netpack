namespace NetPack.Tests;

using System.Threading.Tasks;
using NetPack;
using NetPack.Graph.Visitors;
using NetPack.Syntax;
using NetPack.Syntax.Printer;
using Xunit;

/// <summary>
/// Details of how decorators are lowered. What they do is part of
/// <c>Projects/decorators.txt</c>, where the results are those of the TypeScript compiler.
/// </summary>
public class DecoratorTests
{
    [Theory]
    [InlineData("string", "String")]
    [InlineData("'a' | \"b|c\"", "String")]
    [InlineData("`a${string}`", "String")]
    [InlineData("-5", "Number")]
    [InlineData("5n", "BigInt")]
    [InlineData("true", "Boolean")]
    [InlineData("unique symbol", "Symbol")]
    [InlineData("string | null | undefined", "String")]
    [InlineData("| string\n | number", "Object")]
    [InlineData("| string", "String")]
    [InlineData("A & B", "Object")]
    [InlineData("void", null)]
    [InlineData("null | undefined", null)]
    [InlineData("string[]", "Array")]
    [InlineData("readonly A[]", "Array")]
    [InlineData("[a: string, b?: number]", "Array")]
    [InlineData("A['b']", "Object")]
    [InlineData("A['b'][]", "Array")]
    [InlineData("(string | number)[]", "Array")]
    [InlineData("(string)", "String")]
    [InlineData("(a: string) => void", "Function")]
    [InlineData("new () => A", "Function")]
    [InlineData("((a: string) => void) | null", "Function")]
    [InlineData("{ a: () => void }", "Object")]
    [InlineData("Map<string, () => A>", "Map")]
    [InlineData("a . B", "a.B")]
    [InlineData("typeof a", "Object")]
    [InlineData("keyof A", "Object")]
    [InlineData("A extends B ? C : D", "Object")]
    [InlineData("x is string", "Boolean")]
    [InlineData("asserts x is string", null)]
    [InlineData("string /* | number */", "String")]
    [InlineData("import('a').B", "Object")]
    [InlineData(null, "Object")]
    public void A_type_has_a_constructor(string? type, string? name) => Assert.Equal(name, TypeMetadata.GetName(type));

    [Theory]
    [InlineData("@a.b(c) class A { @d static accessor x = 1; }")]
    [InlineData("x = @a class { @b #c() {} };")]
    [InlineData("class A { accessor; }")]
    [InlineData("class A { accessor = 1; static accessor() {} }")]
    public void The_syntax_is_kept_by_the_printer(string code)
    {
        static string Print(string code)
        {
            var ast = Parser.ParseModule(code, "a.js", new ParserOptions { Tolerant = true });
            Assert.Empty(ast.Diagnostics);
            return JsPrinter.Print(ast, new PrinterOptions { Minify = true });
        }

        var printed = Print(code);
        Assert.Equal(printed, Print(printed));
        Assert.Equal(code.Contains("accessor"), printed.Contains("accessor"));
        Assert.Equal(code.Split('@').Length, printed.Split('@').Length);
    }

    [Fact]
    public async Task Helpers_are_only_included_if_needed()
    {
        using var project = new TestProject(
            ("main.js", "class A { x = 1; accessor y = 2; static accessor z = 3; } console.log(new A().x + new A().y + A.z);"),
            ("other.js", "import './a.js'; import './b.js'; import('./lazy.js');"),
            ("a.js", "class A { @(v => v) m() {} }"), ("b.js", "class B { @(v => v) m() {} }"),
            ("lazy.js", "class C { @(v => v) m() {} }"));
        var files = await project.Bundle("main.js", new BundleOptions { Minify = true });
        Assert.DoesNotContain("initializer", files["main.js"]);
        Assert.DoesNotContain("accessor", files["main.js"]);

        files = await project.Bundle("other.js", new BundleOptions { Minify = true });
        Assert.Single(string.Concat(files.Values).Split("addInitializer")[1..]);
        Assert.DoesNotContain("experimental", files["other.js"]);
        Assert.DoesNotContain("setMetadata", string.Concat(files.Values));
    }

    [Fact]
    public async Task Types_that_are_only_used_as_metadata_are_imported()
    {
        const string code = "import { Service, type Other } from './service'; import { Shape } from './service'; const dec = (t: any) => {}; @dec export class A { constructor(a: Service, b: Shape, c: Other) {} }";
        using var project = new TestProject(
            ("tsconfig.json", """{ "compilerOptions": { "experimentalDecorators": true, "emitDecoratorMetadata": true } }"""),
            ("main.ts", $"(Reflect as any).metadata = (k: any, v: any) => () => console.log(k, v.map((m: any) => m === Object ? 'Object' : m.id).join());\n{code}"),
            ("service.ts", "export class Service { static id = 'Service'; } export interface Shape {} export class Other {}"));
        await project.Bundle("main.ts", new BundleOptions { Minify = true });

        if (await project.Run("import './main.js'") is { } output)
        {
            Assert.Equal("design:paramtypes Service,Object,Object", output);
        }
    }

    [Fact]
    public async Task The_kind_of_decorators_only_applies_to_TypeScript()
    {
        using var project = new TestProject(
            ("tsconfig.json", """{ "compilerOptions": { "experimentalDecorators": true } }"""),
            ("main.js", "import './a.ts'; const dec = (v, c) => console.log(c.kind); class A { @dec x; }"),
            ("a.ts", "const dec = (t: any, k: any) => console.log(k); class A { @dec x; }"));
        await project.Bundle("main.js");

        if (await project.Run("import './main.js'") is { } output)
        {
            Assert.Equal("x\nfield", output);
        }
    }
}
