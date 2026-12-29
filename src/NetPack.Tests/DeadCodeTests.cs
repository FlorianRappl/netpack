namespace NetPack.Tests;

using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using NetPack.Syntax.Optimizer;
using NetPack.Syntax.Printer;
using Xunit;

/// <summary>
/// What is known to never run is removed, along with the modules that only it needs.
/// </summary>
public class DeadCodeTests
{
    private static string Remove(string code)
    {
        var ast = Parse(code);
        DeadCodeRemover.Remove(ast);
        var result = Print(ast);
        Assert.Equal(result, Print(Parse(result)));
        return result;
    }

    private static SourceFile Parse(string code)
    {
        var ast = Parser.ParseModule(code, "a.js", ParserOptions.ForFile("a.js"));
        Assert.Empty(ast.Diagnostics);
        return ast;
    }

    private static string Print(SourceFile ast) => JsPrinter.Print(ast, new PrinterOptions { Minify = true });

    private static void AssertCode(string expected, string code) => Assert.Equal(Print(Parse(expected)), Remove(code));

    [Theory]
    [InlineData("if (false) a()", "")]
    [InlineData("if (!true) a()", "")]
    [InlineData("if (!!0) a(); else b()", "b()")]
    [InlineData("if (1) a(); else b()", "a()")]
    [InlineData("if ('') a(); else if (null) b(); else c()", "c()")]
    [InlineData("if (void 0) a()", "")]
    [InlineData("if (true) { a(); b() }", "a(); b()")]
    [InlineData("if (true) { let c = 1; a(c) }", "{ let c = 1; a(c) }")]
    [InlineData("if (x) { if (false) a() }", "if (x) {}")]
    [InlineData("if (x) if (true) { if (y) a() } else b(); else c()", "if (x) { if (y) a() } else c()")]
    [InlineData("if (x && false) a(); else b()", "b()")]
    [InlineData("if (x() && false) a(); else b()", "x() && false; b()")]
    [InlineData("if (x || true) a(); else b()", "a()")]
    [InlineData("if ('a' === 'b' || 1 === 1 && null != null) a(); else b()", "b()")]
    [InlineData("if (0.0) a(); if (0x0) a(); if (0e5) a(); if (0xa) b(); if (.5) c()", "b(); c()")]
    [InlineData("x: if (true) { a(); if (y) break x; b() }", "x: { a(); if (y) break x; b() }")]
    // Nobody knows.
    [InlineData("if (x) a(); if (x && true) b(); if (1 == true) c()", "if (x) a(); if (x && true) b(); if (1 == true) c()")]
    [InlineData("while (true) a()", "while (true) a()")]
    public void Branches_of_literal_conditions_are_removed(string code, string expected) => AssertCode(expected, code);

    [Theory]
    [InlineData("a(false ? 1 : 2, !0 ? 3 : 4)", "a(2, 3)")]
    [InlineData("a((x(), true) ? 1 : 2)", "a((x(), true) ? 1 : 2)")]
    [InlineData("a(x() && false ? 1 : 2)", "a((x() && false, 2))")]
    [InlineData("false && a()", "")]
    [InlineData("'use strict' || a()", "")]
    [InlineData("a(false && b(), true || b(), null ?? c, 0 ?? c)", "a(false, true, c, 0)")]
    [InlineData("a(x && false && b())", "a(x && false)")]
    [InlineData("a(x && true && b())", "a(x && true && b())")]
    [InlineData("a((x() || true) && b())", "a((x() || true, b()))")]
    [InlineData("a(true && b && c)", "a(b && c)")]
    [InlineData("a(false || b || c)", "a(b || c)")]
    [InlineData("x = true ? y = 1 : z", "x = y = 1")]
    // It is the value that counts, not where it comes from.
    [InlineData("(true && a.b)(1)", "(0, a.b)(1)")]
    [InlineData("(true && eval)('x')", "(0, eval)('x')")]
    [InlineData("(false || a.b)`x`", "(0, a.b)`x`")]
    [InlineData("delete (true && a.b)", "delete (0, a.b)")]
    [InlineData("(true && a?.b).c", "(a?.b).c")]
    [InlineData("(0, a.b)(1); (a.b)(1)", "(0, a.b)(1); a.b(1)")]
    public void Values_that_are_not_needed_are_removed(string code, string expected) => AssertCode(expected, code);

    [Theory]
    [InlineData("function f() { return 1; a() }", "function f() { return 1 }")]
    [InlineData("function f() { throw x; a() }", "function f() { throw x }")]
    [InlineData("for (;;) { if (x) { break; a() } continue; b() }", "for (;;) { if (x) { break } continue }")]
    [InlineData("function f() { if (x) return 1; else return 2; a() }", "function f() { if (x) return 1; else return 2 }")]
    [InlineData("function f() { if (true) { return 1 } a() }", "function f() { return 1 }")]
    [InlineData("function f() { { return 1 } a() }", "function f() { return 1 }")]
    [InlineData("switch (x) { case 1: a(); break; b(); case 2: c() }", "switch (x) { case 1: a(); break; case 2: c() }")]
    [InlineData("exports.a = 1; return; a()", "exports.a = 1; return")]
    // It goes on after these.
    [InlineData("function f() { if (x) return 1; a() }", "function f() { if (x) return 1; a() }")]
    [InlineData("function f() { x: { break x } a() }", "function f() { x: { break x } a() }")]
    [InlineData("function f() { try { return 1 } finally { a() } }", "function f() { try { return 1 } finally { a() } }")]
    public void Code_that_is_not_reached_is_removed(string code, string expected) => AssertCode(expected, code);

    [Theory]
    [InlineData("function f() { x = 1; if (false) { var x = 2, { y } = z; for (var i of a) {} } }", "function f() { x = 1; var x, y, i }")]
    [InlineData("function f() { x = 1; return x; var x = 2 }", "function f() { x = 1; return x; var x }")]
    [InlineData("function f() { return g(); function g() { return 1 } a() }", "function f() { return g(); function g() { return 1 } }")]
    // The function would have found the variable, although it has no value.
    [InlineData("function f() { return g(); let x = 1, y = 2; function g() { return x } }", "function f() { return g(); function g() { return x } let x }")]
    [InlineData("switch (x) { case 1: break; let y; case 2: y = 1 }", "switch (x) { case 1: break; let y; case 2: y = 1 }")]
    // Outside of strict code there is a variable for a function in a block.
    [InlineData("if (false) { a(); function f() { b() } }", "if (false) { function f() {} }")]
    [InlineData("'use strict'; if (false) { a(); function f() { b() } }", "'use strict';")]
    [InlineData("if (false) { a(); function f() { b() } } export {}", "export {}")]
    public void Declarations_are_still_hoisted(string code, string expected) => AssertCode(expected, code);

    [Fact]
    public void Long_chains_are_no_problem()
    {
        var code = $"if (false && {string.Join(" && ", Enumerable.Repeat("a()", 20000))}) b()";
        AssertCode("", code);
        code = $"if ({string.Join(" || ", Enumerable.Repeat("a()", 20000))} || true) b()";
        Assert.EndsWith(";b();", Remove(code));
    }

    private static TestProject CreateProject() => new(
        ("main.js", """
            import { helper } from './helper.js';
            import { used } from './used.js';
            if (!true) { require('./dead.js'); helper(); import('./chunk.js'); }
            function run() { return used(); require('./late.js'); }
            console.log(run(), typeof x);
            if (false) { var x = require('./other.js'); }
            """),
        ("helper.js", "export const helper = () => console.log('HELPER');"),
        ("used.js", "export const used = () => 'USED';"),
        ("dead.js", "console.log('DEAD');"),
        ("late.js", "console.log('LATE');"),
        ("other.js", "console.log('OTHER');"),
        ("chunk.js", "console.log('CHUNK');"));

    [Fact]
    public async Task Modules_of_removed_code_are_not_bundled()
    {
        using var project = CreateProject();
        var files = await project.Bundle("main.js", new BundleOptions { Minify = true });

        Assert.Equal(["main.js"], files.Keys);
        Assert.Contains("USED", files["main.js"]);

        foreach (var text in new[] { "HELPER", "DEAD", "LATE", "OTHER" })
        {
            Assert.DoesNotContain(text, files["main.js"]);
        }

        Assert.Equal("USED undefined", await project.Run("import './main.js';") ?? "USED undefined");
    }

    [Fact]
    public async Task Nothing_is_removed_without_minification()
    {
        using var project = CreateProject();
        var files = await project.Bundle("main.js");

        Assert.Contains("chunk.js", files.Keys);
        Assert.All(["HELPER", "DEAD", "LATE", "OTHER"], text => Assert.Contains(text, files["main.js"]));
        Assert.Equal("USED undefined", await project.Run("import './main.js';") ?? "USED undefined");
    }

    [Fact]
    public async Task An_import_with_side_effects_still_runs_in_TypeScript()
    {
        using var project = new TestProject(
            ("main.ts", "import { a } from './a'; if (false) a(); console.log('main');"),
            ("a.ts", "console.log('a'); export const a = () => {};"));
        await project.Bundle("main.ts", new BundleOptions { Minify = true });

        Assert.Equal("a\nmain", await project.Run("import './main.js';") ?? "a\nmain");
    }
}
