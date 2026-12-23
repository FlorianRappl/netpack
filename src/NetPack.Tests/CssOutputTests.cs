namespace NetPack.Tests;

using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using Xunit;

/// <summary>What happens to stylesheets on the way to the output: which ones end up where,
/// in what order, and that nothing gets lost.</summary>
public class CssOutputTests
{
    private const string Page = """<!doctype html><html><head><link rel="stylesheet" href="./app.css"></head><body></body></html>""";

    private static async Task<string> BundleApp(params (string Name, string Content)[] files)
    {
        using var project = new TestProject([("index.html", Page), .. files]);
        return (await project.Bundle("index.html"))["app.css"];
    }

    private static string Compact(string css) => Regex.Replace(css, @"\s+", "");

    [Fact]
    public async Task Imports_are_inlined_in_order_and_with_their_conditions()
    {
        var css = Compact(await BundleApp(
            ("app.css", """
                @charset "utf-8";
                @import "./a.css";
                @import url("./b.css") screen and (min-width: 10px);
                @import './c.css' layer(base) supports(display: grid) print;
                @import url(./d.css) layer;
                .app { color: red }
                """),
            ("a.css", ".a { color: red }"),
            ("b.css", ".b { color: red }"),
            ("c.css", ".c { color: red }"),
            ("d.css", ".d { color: red }")));

        Assert.DoesNotContain("@import", css);
        var positions = new[] { ".a{", "@mediascreenand(min-width:10px){.b{", "@supports", "@layerbase", ".c{", "@layer{.d{", ".app{" }
            .Select(m => css.IndexOf(m, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, positions);
        Assert.True(positions.IndexOf(positions.Max()) == positions.Count - 1, css);
        Assert.True(positions[0] < positions[1] && positions[1] < positions[4], css);
        Assert.Contains("@mediaprint", css);
    }

    [Fact]
    public async Task An_import_that_is_repeated_counts_once()
    {
        var css = await BundleApp(
            ("app.css", "@import './a.css'; @import './b.css'; .app { color: red }"),
            ("a.css", "@import './shared.css'; .a { color: red }"),
            ("b.css", "@import './shared.css'; @import './app.css'; .b { color: red }"),
            ("shared.css", ".shared { color: red }"));

        foreach (var name in new[] { ".shared", ".a", ".b", ".app" })
        {
            Assert.Single(Regex.Matches(css, Regex.Escape(name) + @"\s*\{"));
        }
    }

    [Fact]
    public async Task An_import_from_elsewhere_stays_and_goes_first()
    {
        var css = await BundleApp(
            ("app.css", "@import './a.css'; @import url(https://example.com/font.css) print; .app { color: red }"),
            ("a.css", "@import 'https://example.com/other.css'; .a { color: red }"));

        Assert.Contains("https://example.com/font.css", css);
        Assert.Contains("https://example.com/other.css", css);
        Assert.True(css.LastIndexOf("@import", StringComparison.Ordinal) < css.IndexOf(".a", StringComparison.Ordinal), css);
    }

    [Fact]
    public async Task Url_references_are_rewritten_wherever_they_are()
    {
        var css = await BundleApp(
            ("app.css", """
                @font-face { font-family: F; src: url("./f.woff2") format("woff2"), url(./f.woff) format("woff"); }
                .a { background: url('./a.png'), url( "./b.png" ) no-repeat; }
                .b { background-image: image-set(url("./a.png") 1x, url("./b.png") 2x); }
                .c { background: url(data:image/png;base64,AAAA); mask: url(#m); content: "url(./a.png)"; }
                .d { background: url(./sub/s.png?x=1#y); }
                @media (min-width: 1px) { .e { background: url(./a.png); } }
                @supports (display: grid) { .f { background: url(./b.png); } }
                :root { --img: url("./a.png"); }
                """),
            ("a.png", "A"), ("b.png", "B"), ("f.woff", "1"), ("f.woff2", "2"), ("sub/s.png", "S"));

        var urls = Regex.Matches(css.Replace("\"url(./a.png)\"", ""), @"url\(\s*[""']?([^""')]+)").Select(m => m.Groups[1].Value).ToList();
        Assert.Contains("\"url(./a.png)\"", css);                        // merely a text
        Assert.Contains("#m", urls);
        Assert.Contains("data:image/png;base64,AAAA", urls);
        Assert.All(urls.Where(m => m.StartsWith('.')), m => Assert.Matches(@"^\./(a|b|f|s)\.\w{6,}\.(png|woff2?)([?#].*)?$", m));
        Assert.Equal(10, urls.Count(m => m.StartsWith('.')));
    }

    [Fact]
    public async Task Nested_rules_and_newer_at_rules_survive()
    {
        var css = Compact(await BundleApp(("app.css", """
            .a { color: red; & .b { color: green; } &:hover { color: blue } .c & { color: yellow } @media print { color: black } }
            @layer base, theme;
            @layer base { .l { color: red } }
            @container (min-width: 1px) { .q { color: red } }
            @keyframes k { from { opacity: 0 } 50% { opacity: .5 } to { opacity: 1 } }
            """)));

        foreach (var part in new[] { "&.b{", "&:hover{", ".c&{", "@layerbase,theme;", "@layerbase{", "@container(min-width:1px){.q{", "@keyframesk{", "50%{" })
        {
            Assert.Contains(part, css);
        }
    }

    [Fact]
    public async Task A_stylesheet_that_is_linked_is_not_injected_too()
    {
        using var project = new TestProject(
            ("index.html", """<!doctype html><html><head><link rel="stylesheet" href="./both.css"></head><body><script src="./app.js"></script></body></html>"""),
            ("app.js", "import './both.css'; import './own.css'; console.log('app');"),
            ("both.css", ".both { color: red }"),
            ("own.css", ".own { color: red }"));
        var files = await project.Bundle("index.html");

        Assert.Contains(".both", files["both.css"]);
        Assert.DoesNotContain(".both", files["app.js"]);
        Assert.Contains(".own", string.Concat(files.Values));
    }

    [Fact]
    public async Task Shared_styles_are_linked_by_the_page_once()
    {
        using var project = new TestProject(
            ("index.html", """<!doctype html><html><head><title>x</title></head><body><script src="./a.js"></script><script src="./b.js"></script></body></html>"""),
            ("a.js", "import './shared.css'; import styles from './shared.module.css'; console.log('a', styles.box);"),
            ("b.js", "import './shared.css'; import styles from './shared.module.css'; console.log('b', styles.box);"),
            ("shared.css", ".shared { color: red }"),
            ("shared.module.css", ".box { color: blue }"));
        var files = await project.Bundle("index.html");

        var all = string.Concat(files.Values);
        Assert.Single(Regex.Matches(all, @"\.shared\s*\{"));
        var name = Regex.Match(all, @"\.(box\w+|\w+box\w*|_\w+)\s*\{").Groups[1].Value;
        Assert.NotEqual("", name);
        Assert.Single(Regex.Matches(all, Regex.Escape(name) + @"\s*\{"));

        foreach (var sheet in files.Keys.Where(m => m.EndsWith(".css", StringComparison.Ordinal)))
        {
            Assert.Single(Regex.Matches(files["index.html"], Regex.Escape(sheet)));
        }
    }

    [Fact]
    public async Task Output_does_not_depend_on_what_is_processed_first()
    {
        using var project = new TestProject(
            ("index.html", """<!doctype html><html><head><link rel="stylesheet" href="./z.css"></head><body><script src="./a.js"></script><script src="./b.js"></script></body></html>"""),
            ("z.css", ".z { background: url(./i.png) }"),
            ("a.js", "import './1.css'; import './2.css'; import './3.css'; import './shared.js';"),
            ("b.js", "import './3.css'; import './2.css'; import './shared.js';"),
            ("shared.js", "import './2.css'; console.log('shared');"),
            ("1.css", ".one { color: red }"), ("2.css", ".two { background: url(./i.png) }"), ("3.css", ".three { color: red }"),
            ("i.png", "I"));
        var first = await project.Bundle("index.html");

        for (var i = 0; i < 8; i++)
        {
            Assert.Equal(first, await project.Bundle("index.html"));
        }
    }

    [Fact]
    public async Task Class_names_are_only_hashed_where_they_are_selectors()
    {
        using var project = new TestProject(
            ("main.js", "import styles from './m.module.css'; import { box } from './m.module.css'; console.log(Object.keys(styles).join(), styles.box === box, styles['with-dash'].includes('with-dash'));"),
            ("m.module.css", """
                .box:hover > .with-dash, .outer:is(.box, .x\:y) { content: ".not-a-class"; background: url(./.hidden.png) }
                .box { margin: .5em; .inner & { color: red } }
                """),
            (".hidden.png", "H"));
        await project.Bundle("main.js", new BundleOptions { Platform = Platform.Node });

        if (await project.Run("globalThis.document = { createElement: () => ({ setAttribute() {}, appendChild() {} }), createTextNode: () => ({}), head: { appendChild() {}, append() {} } }; await import('./main.js');") is { } printed)
        {
            Assert.Equal("box,with-dash,outer,x:y,inner true true", printed);
        }
    }

    [Theory]
    [InlineData("a{}", "")]
    [InlineData("@import 'a';", "a|")]
    [InlineData("/* @import 'no'; */ @import url(a) print; b{} @import 'late';", "a|print")]
    [InlineData("@charset \"utf-8\"; @layer x, y; @import url( \"a b\" ) layer(q) supports(not (color: red)) screen, print;", "a b|layer(q) supports(not (color: red)) screen, print")]
    public void Reads_imports(string css, string expected)
        => Assert.Equal(expected, string.Join(";", CssReferences.ReadImports(css).Imports.Where(m => m.Specifier is not null).Select(m => $"{m.Specifier}|{m.Conditions.Trim()}")));

    [Theory]
    [InlineData("a{b:url(x)}", "a{b:url(<x>)}")]
    [InlineData("a{b:URL( 'x y' )}", "a{b:url(\"<x y>\")}")]
    [InlineData("a{b:url(x\\)y)}", "a{b:url(\"<x)y>\")}")]
    [InlineData("/* url(x) */a{b:'url(x)'}", "/* url(x) */a{b:'url(x)'}")]
    [InlineData("a{b:myurl(x)}", "a{b:myurl(x)}")]
    [InlineData("a{b:image-set('x' 1x, url(y) 2x)}", null)]
    public void Rewrites_urls(string css, string? expected)
    {
        var result = CssReferences.Rewrite(css, url => $"<{url}>");

        if (expected is not null)
        {
            Assert.Equal(expected.Replace("\"", ""), result.Replace("\"", "").Replace("URL(", "url(").Replace("( ", "(").Replace(" )", ")"));
        }
        else
        {
            Assert.Contains("<y>", result);
        }
    }

    [Theory]
    [InlineData("data:x", true)]
    [InlineData("#x", true)]
    [InlineData("mailto:a@b.c", true)]
    [InlineData("https://x", true)]
    [InlineData("//x", true)]
    [InlineData("x.png", false)]
    [InlineData("./x:y.png", false)]
    [InlineData("../x", false)]
    public void Tells_foreign_urls(string url, bool expected) => Assert.Equal(expected, CssReferences.IsForeign(url));
}
