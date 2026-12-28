namespace NetPack.Tests;

using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Syntax;
using NetPack.Syntax.Printer;
using Xunit;

/// <summary>
/// What happens to <c>with { type: "json" }</c>. The types that Node can check are part of
/// <c>Projects/attributes.txt</c>.
/// </summary>
public class ImportAttributesTests
{
    private static string Print(string code, bool minify)
    {
        var ast = Parser.ParseModule(code, "a.ts", new ParserOptions { Tolerant = true, TypeScript = true });
        Assert.Empty(ast.Diagnostics);
        return JsPrinter.Print(ast, new PrinterOptions { Minify = minify }).Trim();
    }

    [Theory]
    [InlineData("import \"a\" with { type: \"json\" };", null)]
    [InlineData("import a, { b } from \"a\" with { type: \"json\", \"x-y\": \"z\" };", null)]
    [InlineData("export { a } from \"a\" with { type: \"json\" };", null)]
    [InlineData("export * from \"a\" with { type: \"json\" };", null)]
    [InlineData("export * as b from \"a\" with { type: \"json\" };", null)]
    [InlineData("import(\"a\", { with: { type: \"json\" } });", null)]
    [InlineData("import(a, b);", null)]
    [InlineData("import(a, b, );", "import(a, b);")]
    [InlineData("import a from \"a\" with {};", "import a from \"a\";")]
    // What it was called before, which is not valid anymore.
    [InlineData("import a from 'a' assert { type: 'json' }", "import a from \"a\" with { type: \"json\" };")]
    [InlineData("import a from 'a'\nassert(a)", "import a from \"a\";\nassert(a);")]
    [InlineData("import a from 'a'\nwith { 'type': 'json', }", "import a from \"a\" with { type: \"json\" };")]
    public void They_are_printed(string code, string? expected)
    {
        Assert.Equal(expected ?? code, Print(code, false));
        Assert.Equal(expected ?? code, Print(Print(code, true), false));
    }

    [Fact]
    public async Task An_external_keeps_them()
    {
        using var project = new TestProject(("main.js", """
            import a from 'a' with { type: 'json' };
            import b from 'a';
            import c from 'https://example.com/a.json' with { type: 'json' };
            import('a', { with: { type: 'json' } });
            console.log(a, b, c);
            """), ("other.js", "console.log(1)"));
        var files = await project.Bundle("main.js", new BundleOptions { Externals = ["a"] });
        var lines = files["main.js"].Split('\n');

        Assert.Single(lines, m => m.EndsWith("from \"a\" with { type: \"json\" };"));
        Assert.Single(lines, m => m.EndsWith("from \"a\";"));
        Assert.Single(lines, m => m.EndsWith("from \"https://example.com/a.json\" with { type: \"json\" };"));
        Assert.Contains("import(\"a\", { with: { type: \"json\" } })", files["main.js"]);

        // There is nothing like that for `require`.
        files = await project.Bundle("main.js", new BundleOptions { Externals = ["a"], Format = NetPack.Graph.ModuleFormat.CommonJs });
        Assert.DoesNotContain(" with ", files["main.js"].Split("import(")[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stylesheet_is_not_applied_on_its_own(bool isLazy)
    {
        using var project = new TestProject(
            ("main.js", isLazy
                ? "import('./a.css', { with: { type: 'css' } }).then(m => console.log(m.default.text));"
                : "import sheet from './a.css' with { type: 'css' }; console.log(sheet.text);"),
            ("a.css", "@import './b.css'; .a { background: url(./a.png) }"), ("b.css", ".b { color: red }"), ("a.png", "png"));

        foreach (var minify in new[] { false, true })
        {
            var files = await project.Bundle("main.js", new BundleOptions { Minify = minify });
            Assert.Equal(2, files.Count);

            if (await project.Run("globalThis.CSSStyleSheet = class { replaceSync(text) { this.text = text; } }; globalThis.document = {}; await import('./main.js');") is { } output)
            {
                Assert.StartsWith(".b{", output);
                Assert.Contains(".a{", output);
                Assert.Contains($"/{files.Keys.Single(m => m != "main.js")}", output);
            }
        }
    }

    [Fact]
    public async Task A_stylesheet_can_be_used_in_both_ways()
    {
        using var project = new TestProject(
            ("index.html", "<!doctype html><script type=\"module\" src=\"./main.js\"></script>"),
            ("main.js", "import sheet from './a.css' with { type: 'css' }; import classes from './a.css'; console.log(sheet, classes.a);"),
            ("a.css", ".a { color: red }"));
        var files = await project.Bundle("index.html");

        Assert.Contains("replaceSync(\".a{", files["main.js"]);
        Assert.Contains("\"a\": \"a_", files["main.js"]);
    }

    [Fact]
    public async Task Attributes_win_against_the_loader()
    {
        using var project = new TestProject(
            ("main.js", "import text from './a.json'; import json from './a.json' with { type: 'json' }; console.log(typeof text, typeof json);"),
            ("a.json", "{}"));
        await project.Bundle("main.js", new BundleOptions { Loader = new System.Collections.Generic.Dictionary<string, string> { [".json"] = "text" } });

        if (await project.Run("import './main.js'") is { } output)
        {
            Assert.Equal("string object", output);
        }
    }
}
