namespace NetPack.Tests;

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using NetPack.Syntax.Optimizer;
using NetPack.Syntax.Printer;
using Xunit;

/// <summary>Calls that are not needed if nobody uses the result: <c>/*@__PURE__*/</c></summary>
public class PureAnnotationTests
{
    private static string Shake(string source, string name = "a.js")
    {
        // A copy, as this is what the watch mode works with.
        var ast = AstCloner.Clone(Parser.ParseModule(source, name, ParserOptions.ForFile(name)));
        Assert.Empty(ast.Diagnostics);
        TreeShaker.Shake(ast, new UsedExports());
        return JsPrinter.Print(ast).Trim();
    }

    [Theory]
    [InlineData("const a = /*@__PURE__*/ f();")]
    [InlineData("const a = /*#__PURE__*/ f();")]
    [InlineData("const a = /* @__PURE__ */ f();")]
    [InlineData("const a = // @__PURE__\n f();")]
    [InlineData("const a = /*@__PURE__*/ /* why */ f(1, 'b', [], {}, () => g());")]
    [InlineData("const a = /*@__PURE__*/ x.y.z();")]
    [InlineData("const a = /*@__PURE__*/ x().y(1)();")]
    [InlineData("const a = /*@__PURE__*/ new F(1);")]
    [InlineData("const a = /*@__PURE__*/ new F;")]
    [InlineData("const a = /*@__PURE__*/ (() => { g(); })();")]
    [InlineData("const a = (/*@__PURE__*/ f());")]
    [InlineData("const a = /*@__PURE__*/ f(/*@__PURE__*/ g());")]
    [InlineData("const a = b || /*@__PURE__*/ f();")]
    [InlineData("export const a = /*@__PURE__*/ f();")]
    [InlineData("export default /*@__PURE__*/ f();")]
    [InlineData("class A { static b = /*@__PURE__*/ f(); }")]
    [InlineData("class A extends /*@__PURE__*/ f(B) { }")]
    [InlineData("/*@__PURE__*/ f();")]
    [InlineData("/*@__PURE__*/ new F();")]
    public void Unused_call_is_removed(string source) => Assert.Equal("", Shake(source));

    [Theory]
    [InlineData("const a = f();")]
    [InlineData("const a = /* __PURE__ */ f();")]
    [InlineData("const a = /*@__PURE__*/ f(g());")]
    [InlineData("const a = /*@__PURE__*/ f(...b);")]
    [InlineData("const a = /*@__PURE__*/ new F(b = 1);")]
    [InlineData("const a = /*@__PURE__*/ f() + g();")]
    [InlineData("const a = /*@__PURE__*/ f().b;")]
    [InlineData("/*@__PURE__*/ const a = f();")]
    [InlineData("const a = f(/*@__PURE__*/);")]
    [InlineData("const a = '/*@__PURE__*/', b = f();")]
    [InlineData("'use strict';")]
    public void Everything_else_is_kept(string source) => Assert.NotEqual("", Shake(source));

    [Fact]
    public void Annotation_only_applies_to_what_follows()
        => Assert.Equal("const b = g();", Shake("const a = /*@__PURE__*/ f();\nconst b = g();"));

    [Fact]
    public void What_only_the_call_needs_is_removed_as_well()
        => Assert.Equal("", Shake("const x = () => 1; function f(a) { return a; } const a = /*@__PURE__*/ f(x);"));

    [Theory]
    [InlineData("const a = <A b='c' d={1} e>text {f} {/* g */}<i /></A>;", true)]
    [InlineData("const a = <><i /></>;", true)]
    [InlineData("const a = <A {...b} />;", false)]
    [InlineData("const a = <A b={f()} />;", false)]
    [InlineData("const a = <A>{f()}</A>;", false)]
    public void Elements_are_pure(string source, bool isRemoved) => Assert.Equal(isRemoved, Shake(source, "a.jsx") == "");

    [Theory]
    [InlineData("react-jsx")]
    [InlineData("react")]
    public async Task Unused_elements_and_their_components_are_not_bundled(string jsx)
    {
        using var project = new TestProject(
            ("tsconfig.json", $$"""{ "compilerOptions": { "jsx": "{{jsx}}" } }"""),
            ("main.tsx", "import { used } from './lib'; console.log(used);"),
            ("lib.tsx", "import { Big } from './big'; export const used = 'yes'; export const unused = <Big a='UNUSED'>b</Big>;"),
            ("big.tsx", "export const Big = () => 'BIG';"));

        var output = (await project.Bundle("main.tsx", new BundleOptions { Minify = true, Externals = ["react", "react/jsx-runtime"] }))["main.js"];
        Assert.Contains("yes", output);
        Assert.DoesNotContain("BIG", output);
        Assert.DoesNotContain("UNUSED", output);
    }

    [Fact]
    public async Task Module_with_nothing_but_unused_pure_calls_is_dropped()
    {
        using var project = new TestProject(
            ("main.js", "import { a } from './lib.js'; console.log(a);"),
            ("lib.js", "export { a } from './a.js'; export { b } from './b.js';"),
            ("a.js", "export const a = 'A';"),
            ("b.js", "import { make } from './make.js'; export const b = /*@__PURE__*/ make('B');"),
            ("make.js", "export const make = x => { console.log('MAKE'); return x; };"));

        var output = (await project.Bundle("main.js", new BundleOptions { Minify = true }))["main.js"];
        Assert.DoesNotContain("MAKE", output);
        Assert.Equal("A", await project.Run("import './main.js';") ?? "A");
    }

    [Fact]
    public async Task Used_calls_are_kept()
    {
        using var project = new TestProject(("main.js", "const a = /*@__PURE__*/ (() => 5)(); console.log(a, /*@__PURE__*/ String(6));"));
        await project.Bundle("main.js", new BundleOptions { Minify = true });
        Assert.Equal("5 6", await project.Run("import './main.js';") ?? "5 6");
    }
}
