namespace NetPack.Tests;

using System;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Commands;
using NetPack.Graph;
using NetPack.Graph.Visitors;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using NetPack.Syntax.Printer;
using Xunit;

/// <summary>What is meant for development does not have to be in the output.</summary>
public class DropTests
{
    private const DropKinds All = DropKinds.Console | DropKinds.Debugger;

    private static SourceFile Parse(string code)
    {
        var ast = Parser.ParseModule(code, "a.js", ParserOptions.ForFile("a.js"));
        Assert.Empty(ast.Diagnostics);
        return ast;
    }

    private static string Print(SourceFile ast) => JsPrinter.Print(ast, new PrinterOptions { Minify = true });

    private static void AssertCode(string expected, string code, DropKinds kinds)
    {
        var ast = Parse(code);
        CodeDropper.Drop(ast, code, kinds);
        var result = Print(ast);
        Assert.Equal(Print(Parse(expected)), result);
        Assert.Equal(result, Print(Parse(result)));
    }

    [Theory]
    [InlineData("a(); console.log(b()); c()", "a(); c()")]
    [InlineData("console['log'](1); console?.log(1); console.log?.(1); (console.log)(1); (console.log(1))", "")]
    [InlineData("console.log.call(console, 1); console.log.apply(console, [a()])", "")]
    [InlineData("if (a) console.log(1); else b()", "if (a) ; else b()")]
    [InlineData("for (const x of y) console.log(x)", "for (const x of y) ;")]
    // Someone uses the result.
    [InlineData("a(console.log(1), 2)", "a(void 0, 2)")]
    [InlineData("a && console.log(1)", "a && void 0")]
    [InlineData("const f = () => console.log(1)", "const f = () => void 0")]
    [InlineData("a(), console.log(b(console.warn(1))), c()", "a(), void 0, c()")]
    // Nothing is logged.
    [InlineData("const log = console.log; log(1)", "const log = console.log; log(1)")]
    [InlineData("const log = console.log.bind(console); log(1)", "const log = console.log.bind(console); log(1)")]
    [InlineData("a.console.log(1); my.console(); console(1); new console.Console()", "a.console.log(1); my.console(); console(1); new console.Console()")]
    [InlineData("console.log = a; debugger", "console.log = a; debugger")]
    public void Calls_of_console_are_removed(string code, string expected) => AssertCode(expected, code, DropKinds.Console);

    [Theory]
    [InlineData("const console = a; console.log(1)")]
    [InlineData("import { console } from 'a'; console.log(1)")]
    [InlineData("export const console = a; function f() { console.log(1) }")]
    [InlineData("function f(console) { console.log(1) }")]
    [InlineData("function f() { console.log(1); if (a) { var console = b } }")]
    [InlineData("try {} catch (console) { console.log(1) }")]
    public void Variables_with_the_name_console_are_not_affected(string code) => AssertCode(code, code, All);

    [Fact]
    public void Another_scope_does_not_matter()
        => AssertCode("function f(console) { console.log(1) }", "function f(console) { console.log(1) } console.log(2)", All);

    [Theory]
    [InlineData(DropKinds.Debugger, "a(); console.log(1)")]
    [InlineData(DropKinds.Console, "a(); debugger")]
    [InlineData(All, "a()")]
    [InlineData(DropKinds.None, "a(); debugger; console.log(1)")]
    public void Kinds_can_be_combined(DropKinds kinds, string expected) => AssertCode(expected, "a(); debugger; console.log(1)", kinds);

    [Fact]
    public void Debugger_statements_are_removed()
        => AssertCode("function f() { if (a) ; return 1 }", "function f() { debugger; if (a) debugger; return 1 }", DropKinds.Debugger);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_is_only_logged_is_not_needed(bool minify)
    {
        using var project = new TestProject(
            ("main.js", "import { used } from './lib.js'; console.log(require('./big.js')); debugger; globalThis.process.stdout.write(`${used(console.info('x'))}`);"),
            ("lib.js", "export const used = (x) => { console.warn('LIB'); return typeof x; };"),
            ("big.js", "module.exports = 'BIG';"));
        var files = await project.Bundle("main.js", new() { Drop = All, Minify = minify, Platform = Platform.Node });
        var code = Assert.Single(files).Value;

        Assert.All(["BIG", "LIB", "console", "debugger"], text => Assert.DoesNotContain(text, code));
        Assert.Equal("undefined", await project.Run("import './main.js';") ?? "undefined");
    }

    [Fact]
    public async Task Imports_of_TypeScript_still_run()
    {
        using var project = new TestProject(
            ("main.ts", "import { a } from './a'; console.log(a);"),
            ("a.ts", "globalThis.process.stdout.write('ran'); export const a = 1;"));
        await project.Bundle("main.ts", new() { Drop = DropKinds.Console, Platform = Platform.Node });

        Assert.Equal("ran", await project.Run("import './main.js';") ?? "ran");
    }

    [Fact]
    public void Kinds_are_an_option()
    {
        Assert.Equal(DropKinds.None, BundleCommand.ParseDrop([]));
        Assert.Equal(All, BundleCommand.ParseDrop(["console", "Debugger"]));
        Assert.Equal(All, BundleCommand.ParseDrop(["console,debugger"]));
        Assert.Contains("console, debugger", Assert.Throws<InvalidOperationException>(() => BundleCommand.ParseDrop(["all"])).Message);
    }

    [Theory]
    [InlineData("bundle")]
    [InlineData("serve")]
    [InlineData("analyze")]
    public void Presets_support_the_option(string verb)
    {
        using var project = new TestProject(("p.json", """{ "drop": ["console", "debugger"] }"""));

        Assert.Equal(
            [verb, "a.js", "--drop", "console", "debugger"],
            Arguments.Normalize(Assert.Single(PresetArgs.Apply([verb, "a.js", "--preset", project.PathOf("p.json")]))));
        Assert.Equal(
            [verb, "a.js", "--drop", "console"],
            Arguments.Normalize(Assert.Single(PresetArgs.Apply([verb, "a.js", "--drop", "console", "--preset", project.PathOf("p.json")]))));
    }
}
