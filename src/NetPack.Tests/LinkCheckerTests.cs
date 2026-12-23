namespace NetPack.Tests;

using System.Linq;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Syntax;
using Xunit;

/// <summary>Imports of names that do not exist, and calls of <c>require</c> in a browser.</summary>
public class LinkCheckerTests
{
    private static async Task<string[]> GetMessages(Platform platform, params (string, string)[] files)
    {
        using var project = new TestProject(files);
        using var graph = await Traverse.From(project.PathOf(files[0].Item1), [], [], platform: platform, quiet: true);
        return [.. graph.Context.Messages.Select(m => $"{(m.Severity == DiagnosticSeverity.Error ? "" : "(warning) ")}{System.IO.Path.GetFileName(m.FileName)}:{m.Line}:{m.Column} {m.Text}")];
    }

    [Theory]
    [InlineData("import { a, b as c } from './m.js';", "main.js:1:13 \"./m.js\" has no export named \"b\".")]
    [InlineData("\n\n  import x from './m.js';", "main.js:3:10 \"./m.js\" has no default export.")]
    [InlineData("export { b } from './m.js';", "main.js:1:10 \"./m.js\" has no export named \"b\".")]
    [InlineData("export { default } from './m.js';", "main.js:1:10 \"./m.js\" has no default export.")]
    [InlineData("export { default as x } from './m.js';", "main.js:1:10 \"./m.js\" has no default export.")]
    // Not even by way of others.
    [InlineData("import { b } from './star.js';", "main.js:1:10 \"./star.js\" has no export named \"b\".")]
    [InlineData("import d from './star-default.js';", "main.js:1:8 \"./star-default.js\" has no default export.")]
    [InlineData("import { b } from './cycle.js';", "main.js:1:10 \"./cycle.js\" has no export named \"b\".")]
    public async Task Missing_exports_are_errors(string source, string expected)
        => Assert.Equal([expected], await GetMessages(Platform.Web,
            ("main.js", source),
            ("m.js", "export const a = 1;"),
            ("star.js", "export * from './m.js';"),
            ("star-default.js", "export * from './default.js';"),
            ("default.js", "export default 1;"),
            ("cycle.js", "export * from './cycle2.js';"),
            ("cycle2.js", "export * from './cycle.js'; export * from './m.js';")));

    [Theory]
    [InlineData("import { a, b, c, d, e, f, g, h, i, default as j } from './all.js';")]
    [InlineData("import { a } from './star.js'; import * as ns from './star.js'; import './star.js'; console.log(ns.nope);")]
    [InlineData("import { whatever } from './cjs.js'; import x from './cjs.js'; export { y } from './cjs.js';")]
    [InlineData("import { whatever } from './star-cjs.js';")]
    [InlineData("import { whatever } from './mixed.js';")]
    [InlineData("import { whatever } from './star-external.js';")]
    [InlineData("import data, { key } from './data.json'; import text from './text.txt';")]
    [InlineData("import x, { y } from 'https://example.com/x.js';")]
    [InlineData("import { nothing } from './script.js';")]
    public async Task Others_are_fine(string source)
        => Assert.DoesNotContain(await GetMessages(Platform.Web,
            ("main.js", source),
            ("all.js", "export const a = 1, { b, x: [c] } = {}; export function d() {} export class e {} let f; export { f, f as g }; export * as h from './m.js'; export { a as i } from './m.js'; export default 1;"),
            ("m.js", "export const a = 1;"),
            ("star.js", "export * from './m.js';"),
            ("cjs.js", "exports.x = 1;"),
            ("star-cjs.js", "export * from './cjs.js';"),
            ("mixed.js", "export const a = 1; exports.b = 2;"),
            ("star-external.js", "export * from 'https://example.com/x.js';"),
            ("data.json", """{ "key": 1 }"""),
            ("text.txt", "text"),
            ("script.js", "console.log(1);")), m => m.Contains("has no"));

    [Theory]
    [InlineData("import { Type, a } from './m'; const x: Type = a; console.log(x);", null)]
    [InlineData("export { Type, Shape, Ambient } from './m';", null)]
    [InlineData("import { Type } from './m'; export { Type };", null)]
    [InlineData("export { Listed } from './m'; export { Other } from './star';", null)]
    [InlineData("import type { Nope } from './m'; import { type Nope2 } from './m'; export type { Nope3 } from './m'; export { type Nope4 } from './m';", null)]
    // Its types are in another file.
    [InlineData("export { Props } from 'lib';", null)]
    [InlineData("import { Props } from 'lib'; export { Props };", null)]
    [InlineData("export { Props } from './star-lib';", null)]
    [InlineData("import { nope } from 'lib'; console.log(nope);", "main.ts:1:10 \"lib\" has no export named \"nope\".")]
    [InlineData("export { nope } from './m';", "main.ts:1:10 \"./m\" has no export named \"nope\".")]
    [InlineData("import { nope } from './m'; console.log(nope);", "main.ts:1:10 \"./m\" has no export named \"nope\".")]
    public async Task Types_are_not_missing(string source, string? expected)
    {
        var messages = await GetMessages(Platform.Web,
            ("main.ts", source),
            ("m.ts", "export type Type = number; export interface Shape { } export abstract class Ambient { } export const a = 1; interface Own { } export type { Own as Listed };"),
            ("star.ts", "export * from './star2';"),
            ("star2.ts", "export interface Other { }"),
            ("star-lib.ts", "export * from 'lib';"),
            ("node_modules/lib/package.json", """{ "module": "i.js" }"""),
            ("node_modules/lib/i.js", "export const a = 1;"));
        Assert.Equal(expected is null ? [] : [expected], messages);
    }

    [Fact]
    public async Task Is_only_a_warning_if_types_cannot_be_told_apart()
        => Assert.Equal(["(warning) main.ts:1:10 \"./m\" has no export named \"nope\"."], await GetMessages(Platform.Web,
            ("main.ts", "import { nope } from './m';"),
            ("tsconfig.json", """{ "compilerOptions": { "verbatimModuleSyntax": true } }"""),
            ("m.ts", "export const a = 1;")));

    [Fact]
    public async Task Mistakes_of_packages_do_not_fail_the_build()
        => Assert.Equal(["(warning) i.js:1:10 \"./m.js\" has no export named \"nope\"."], await GetMessages(Platform.Web,
            ("main.js", "import 'lib';"),
            ("node_modules/lib/package.json", """{ "module": "i.js" }"""),
            ("node_modules/lib/i.js", "import { nope } from './m.js'; console.log(nope);"),
            ("node_modules/lib/m.js", "export const a = 1;")));

    [Fact]
    public async Task Broken_modules_are_only_reported_once()
        => Assert.All(await GetMessages(Platform.Web, ("main.js", "import { a } from './m.js';"), ("m.js", "export const = 1;")), m => Assert.StartsWith("m.js", m));

    [Theory]
    [InlineData("const name = f(); require(name);", true)]
    [InlineData("function load(name) { return require(name + '.js'); }", true)]
    [InlineData("if (typeof require === 'function') { require(f()); }", false)]
    [InlineData("const load = typeof require !== 'undefined' && (name => require(name));", false)]
    [InlineData("try { require(f()); } catch { }", false)]
    [InlineData("(function (require) { require(f()); })(g);", false)]
    [InlineData("const require = g(); require(f());", false)]
    [InlineData("obj.require(f());", false)]
    public async Task Computed_requires_only_work_with_a_runtime(string source, bool isReported)
    {
        var messages = await GetMessages(Platform.Web, ("main.js", source));
        Assert.Equal(isReported ? 1 : 0, messages.Length);
        Assert.All(messages, m => Assert.StartsWith("(warning) main.js:1:", m));
        Assert.Empty(await GetMessages(Platform.Node, ("main.js", source)));
        Assert.Empty(await GetMessages(Platform.Deno, ("main.js", source)));
    }

    [Fact]
    public async Task Mistake_is_noticed_again_when_watching()
    {
        using var project = new TestProject(("main.js", "import { b } from './m.js'; console.log(b);"), ("m.js", "export const a = 1;"));
        var cache = new BuildCache();

        async Task<int> Build()
        {
            using var graph = await Traverse.From(project.PathOf("main.js"), [], [], quiet: true, buildCache: cache);
            return graph.Context.Messages.Count;
        }

        Assert.Equal(1, await Build());
        Assert.Equal(1, await Build());
        project.Edit("m.js", "export const b = 1;");
        Assert.Equal(0, await Build());
    }
}
