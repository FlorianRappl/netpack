namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using NetPack.Graph.Bundles;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using NetPack.Syntax.Printer;
using Xunit;

/// <summary>
/// What <c>--define</c> replaces, and above all what it leaves alone.
/// </summary>
public class ConstantsTests
{
    private static string Replace(string code, params (string Key, string Value)[] defines)
    {
        var constants = new Constants(defines.Select(m => KeyValuePair.Create(m.Key, m.Value)));
        code = constants.ReplaceText(code);
        var ast = Parse(code);
        constants.Replace(ast, code);
        var result = Print(ast);
        // Parentheses are the printer's business, but it has to know when to use them.
        Assert.Equal(result, Print(Parse(result)));
        return result;
    }

    private static SourceFile Parse(string code)
    {
        var ast = Parser.ParseModule(code, "a.tsx", ParserOptions.ForFile("a.tsx"));
        Assert.Empty(ast.Diagnostics);
        return ast;
    }

    private static string Print(SourceFile ast) => JsPrinter.Print(ast, new PrinterOptions { Minify = true });

    /// <summary>Compares the code regardless of its format.</summary>
    private static void AssertCode(string expected, string actual) => Assert.Equal(Print(Parse(expected)), actual);

    private static string ReplaceEnv(string code) => Replace(code, ("process.env.NODE_ENV", "'production'"));

    [Theory]
    [InlineData("a(process.env.NODE_ENV)", "a(\"production\")")]
    [InlineData("a(process.env['NODE_ENV'])", "a(\"production\")")]
    [InlineData("a(process?.env?.NODE_ENV)", "a(\"production\")")]
    [InlineData("a(process.env.NODE_ENV.length)", "a(\"production\".length)")]
    [InlineData("a({ x: process.env.NODE_ENV })", "a({x:\"production\"})")]
    [InlineData("a[process.env.NODE_ENV] = 1", "a[\"production\"]=1")]
    [InlineData("a(`${process.env.NODE_ENV}`)", "a(`${\"production\"}`)")]
    [InlineData("a(<b c={process.env.NODE_ENV} />)", "a(<b c={\"production\"}/>)")]
    // Something else.
    [InlineData("a('process.env.NODE_ENV')", "a(\"process.env.NODE_ENV\")")]
    [InlineData("a(`process.env.NODE_ENV`)", "a(`process.env.NODE_ENV`)")]
    [InlineData("a(/process.env.NODE_ENV/)", "a(/process.env.NODE_ENV/)")]
    [InlineData("a(process.env.NODE_ENV_2)", "a(process.env.NODE_ENV_2)")]
    [InlineData("a(my.process.env.NODE_ENV)", "a(my.process.env.NODE_ENV)")]
    [InlineData("a(process.env[NODE_ENV])", "a(process.env[NODE_ENV])")]
    [InlineData("a(process.env)", "a(process.env)")]
    public void Finds_a_path_in_any_notation(string code, string expected)
        => AssertCode(expected, ReplaceEnv(code));

    [Theory]
    [InlineData("process.env.NODE_ENV = 'test'", "process.env.NODE_ENV=\"test\"")]
    [InlineData("process.env.NODE_ENV = process.env.NODE_ENV || 'test'", "process.env.NODE_ENV=\"production\"")]
    [InlineData("process.env.NODE_ENV ??= 'test'", "process.env.NODE_ENV??=\"test\"")]
    [InlineData("delete process.env.NODE_ENV", "delete process.env.NODE_ENV")]
    [InlineData("process.env.NODE_ENV++", "process.env.NODE_ENV++")]
    [InlineData("[process.env.NODE_ENV] = a", "[process.env.NODE_ENV]=a")]
    [InlineData("for (process.env.NODE_ENV of a) {}", "for(process.env.NODE_ENV of a){}")]
    public void Leaves_what_is_written_to(string code, string expected)
        => AssertCode(expected, ReplaceEnv(code));

    [Theory]
    [InlineData("f(DEBUG)", "f(false)")]
    [InlineData("f({ DEBUG })", "f({DEBUG:false})")]
    [InlineData("f(typeof DEBUG)", "f(\"boolean\")")]
    [InlineData("function f(DEBUG) { return DEBUG }", "function f(DEBUG){return DEBUG}")]
    [InlineData("function f() { return DEBUG; var DEBUG }", "function f(){return DEBUG;var DEBUG}")]
    [InlineData("f(DEBUG => DEBUG, DEBUG)", "f(DEBUG=>DEBUG,false)")]
    [InlineData("{ let DEBUG = 1; f(DEBUG) } f(DEBUG)", "{let DEBUG=1;f(DEBUG)}f(false)")]
    [InlineData("const DEBUG = 1; f(DEBUG)", "const DEBUG=1;f(DEBUG)")]
    [InlineData("f(a.DEBUG, { DEBUG: 1 })", "f(a.DEBUG,{DEBUG:1})")]
    [InlineData("class A { DEBUG = DEBUG; static DEBUG() {} }", "class A{DEBUG=false;static DEBUG(){}}")]
    [InlineData("DEBUG: for (;;) break DEBUG", "DEBUG:for(;;)break DEBUG")]
    [InlineData("import { DEBUG } from 'a'; f(DEBUG)", "import{DEBUG}from\"a\";f(DEBUG)")]
    public void Knows_the_names_that_are_declared(string code, string expected)
        => AssertCode(expected, Replace(code, ("DEBUG", "false")));

    [Theory]
    [InlineData("import process from 'process'; a(process.env.NODE_ENV)", true)]
    [InlineData("import process from 'node:process'; a(process.env.NODE_ENV)", true)]
    [InlineData("const process = require('process'); a(process.env.NODE_ENV)", true)]
    [InlineData("import process from './mine'; a(process.env.NODE_ENV)", false)]
    [InlineData("const process = { env: {} }; a(process.env.NODE_ENV)", false)]
    public void The_module_called_process_provides_the_same_object(string code, bool isReplaced)
        => Assert.Equal(isReplaced, ReplaceEnv(code).Contains("a(\"production\")"));

    [Theory]
    [InlineData("1 + 2", "a(X * 3)", "a((1+2)*3)")]
    [InlineData("42", "a(X.toFixed())", "a((42).toFixed())")]
    [InlineData("-1", "a(X ** 2)", "a((-1)**2)")]
    [InlineData("{ a: 1 }", "X", "({a:1})")]
    [InlineData("{ a: 1 }", "a(X.a)", "a({a:1}.a)")]
    [InlineData("function () {}", "X", "(function(){})")]
    [InlineData("() => 1", "X()", "(()=>1)()")]
    [InlineData("a, b", "f(X)", "f((a,b))")]
    [InlineData("console.log", "X(1)", "console.log(1)")]
    [InlineData("undefined", "a(X)", "a(undefined)")]
    [InlineData("null", "a(X ?? 1)", "a(1)")]
    [InlineData("1 // one", "a(X)", "a(1)")]
    public void Any_expression_can_be_used(string value, string code, string expected)
        => AssertCode(expected, Replace(code, ("X", value)));

    [Fact]
    public void What_is_no_name_or_no_expression_is_replaced_as_text()
    {
        AssertCode("a(\"v1.2\")", Replace("a('v@VERSION@')", ("@VERSION@", "1.2")));
        AssertCode("if(1)a()", Replace("HOOK a()", ("HOOK", "if (1)")));
    }

    [Fact]
    public void One_name_can_be_the_beginning_of_another()
    {
        var defines = new[] { ("import.meta.env.A", "1"), ("import.meta.env.AB", "2"), ("A", "3"), ("A.B", "4") };
        AssertCode("f(1,2,3,4,(3).C)", Replace("f(import.meta.env.A, import.meta.env.AB, A, A.B, (A).C)", defines));
    }

    [Theory]
    [InlineData("if (DEBUG) a(); else b()", "b()")]
    [InlineData("if (!DEBUG) a(); else b()", "a()")]
    [InlineData("if (!DEBUG) { let c; a(c) }", "{ let c; a(c) }")]
    [InlineData("if (DEBUG) a()", "")]
    [InlineData("if (DEBUG) { var x = 1, { y } = c; { var z } let l } x = 2", "var x, y, z; x = 2")]
    [InlineData("if (DEBUG) { var x = 1 } else b()", "{ var x; b() }")]
    [InlineData("if (DEBUG) { () => { var x } }", "")]
    [InlineData("if (c) d(); else if (DEBUG) a(); else b()", "if (c) d(); else b()")]
    [InlineData("a(DEBUG ? 1 : 2, !DEBUG ? 3 : 4)", "a(2, 3)")]
    [InlineData("DEBUG && a()", "")]
    [InlineData("DEBUG && a() && b()", "")]
    [InlineData("!DEBUG && a() && b()", "a() && b()")]
    [InlineData("a() && DEBUG && b()", "a() && false && b()")]
    [InlineData("DEBUG || a() || b()", "a() || b()")]
    [InlineData("c(DEBUG ?? a())", "c(false)")]
    [InlineData("c((DEBUG) || (a, b))", "c((a, b))")]
    [InlineData("typeof DEBUG !== 'undefined' && DEBUG && a()", "")]
    [InlineData("if (typeof DEBUG === 'undefined') a(); else b()", "b()")]
    [InlineData("if (DEBUG === true) a(); else b()", "b()")]
    [InlineData("if (DEBUG == c) a(); else b()", "if (false == c) a(); else b()")]
    [InlineData("(!DEBUG && a.log)(1)", "(0, a.log)(1)")]
    [InlineData("(DEBUG ? a : b)(1)", "b(1)")]
    [InlineData("a.log(1)", "a.log(1)")]
    [InlineData("x = DEBUG ? y = 1 : z = 2", "x = z = 2")]
    [InlineData("!DEBUG && function () {}()", "(function () {})()")]
    // Not decided by one of the constants.
    [InlineData("if (false) a(); if (1) b(); 0 && c(); while (true) d(DEBUG)", "if (false) a(); if (1) b(); 0 && c(); while (true) d(false)")]
    public void What_is_decided_by_a_constant_is_removed(string code, string expected)
        => AssertCode(expected, Replace(code, ("DEBUG", "false")));

    [Theory]
    [InlineData("if (process.env.NODE_ENV === 'production') a(); else b()", "a()")]
    [InlineData("if ('production' !== process.env.NODE_ENV) a(); else b()", "b()")]
    [InlineData("if (process.env.NODE_ENV != 'production') a(); else b()", "b()")]
    [InlineData("process.env.NODE_ENV !== 'production' ? a(c, 'text') : void 0", "void 0")]
    [InlineData("if (process.env.NODE_ENV !== 'production' && c || d) a()", "if (d) a()")]
    [InlineData("var e = process.env.NODE_ENV; if (e === 'production') a()", "var e = 'production'; if (e === 'production') a()")]
    [InlineData("a(process.env.NODE_ENV || 'development')", "a('production')")]
    public void The_usual_checks_of_packages_are_decided(string code, string expected)
        => AssertCode(expected, ReplaceEnv(code));

    [Fact]
    public async Task Constants_decide_which_branch_and_module_is_used()
    {
        using var project = new TestProject(
            ("main.js", "if (__DEV__) require('./dev'); else require('./prod'); export default process.env.NODE_ENV === 'production' ? 'live' : 'test';"),
            ("dev.js", "console.log('DEVELOPMENT')"),
            ("prod.js", "console.log('PRODUCTION')"));
        var files = await project.Bundle("main.js", new BundleOptions { Define = new Dictionary<string, string> { ["__DEV__"] = "false" }, Minify = true });

        Assert.DoesNotContain("DEVELOPMENT", files["main.js"]);
        Assert.Contains("PRODUCTION", files["main.js"]);
    }

    [Theory]
    [InlineData("app.vue", "<template><p>{{ mode }}</p></template><script>export default { data: () => ({ mode: process.env.NODE_ENV, url: import.meta.env.VITE_URL }) }</script>")]
    [InlineData("app.ts", "export const mode: string = process.env.NODE_ENV!, url = import.meta.env.VITE_URL as string;")]
    public async Task Every_language_has_them(string name, string content)
    {
        using var project = new TestProject((name, content), ("main.js", $"import * as app from './{name}'; console.log(app);"),
            (".env", "VITE_URL=https://example.com/\"a\"\nVITE_URL_2=other"));
        using var graph = await Traverse.From(project.PathOf("main.js"), ["vue"], [], envVars: EnvLoader.LoadExpressions(project.Source), quiet: true);
        var output = graph.Context.Bundles.Values.OfType<JsBundle>().First(b => b.IsPrimary).Stringify(new OutputOptions { IsOptimizing = false, IsReloading = false });

        Assert.Contains("\"production\"", output);
        Assert.Contains("https://example.com/\\\"a\\\"", output);
        Assert.DoesNotContain("process.env", output);
        Assert.DoesNotContain("import.meta", output);
    }

    [Theory]
    [InlineData(false, null, "production", false)]
    [InlineData(true, null, "development", true)]
    [InlineData(false, "development", "development", true)]
    [InlineData(false, "staging", "staging", false)]
    [InlineData(true, "staging", "staging", true)]
    [InlineData(true, "production", "production", false)]
    public async Task The_mode_is_known(bool devServer, string? mode, string expected, bool isDevelopment)
    {
        using var project = new TestProject(("main.js", "console.log(import.meta.env.MODE, import.meta.env.DEV, import.meta.env.PROD);"));
        using var graph = await Traverse.From(project.PathOf("main.js"), [], [], devServer: devServer, mode: mode, quiet: true);
        var output = graph.Context.Bundles.Values.OfType<JsBundle>().First(b => b.IsPrimary).Stringify(new OutputOptions { IsOptimizing = false, IsReloading = false });

        Assert.Contains($"console.log(\"{expected}\", {(isDevelopment ? "true, false" : "false, true")})", output);
    }

    [Fact]
    public async Task The_mode_decides_about_branches()
    {
        using var project = new TestProject(("main.js", "if (import.meta.env.DEV) { import('./dev.js'); } console.log(import.meta.env.PROD ? 'shipped' : 'local');"), ("dev.js", "console.log('tools');"));
        var files = await project.Bundle("main.js");
        Assert.Equal(["main.js"], files.Keys);
        Assert.DoesNotContain("local", files["main.js"]);

        files = await project.Bundle("main.js", new BundleOptions { Define = new Dictionary<string, string> { ["import.meta.env.PROD"] = "false" } });
        Assert.DoesNotContain("shipped", files["main.js"]);
    }

    [Fact]
    public async Task The_source_map_has_the_code_as_it_is_in_the_file()
    {
        using var project = new TestProject(("main.js", "const a = process.env.NODE_ENV; export default a;"));
        var files = await project.Bundle("main.js", new BundleOptions { SourceMaps = SourceMapMode.Linked });
        Assert.Contains("const a = process.env.NODE_ENV;", files["main.js.map"]);
    }
}
