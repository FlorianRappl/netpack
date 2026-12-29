namespace NetPack.Tests;

using System;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using Xunit;

/// <summary>What the explicit modes of <c>--css</c> do to the output.</summary>
public class CssOutputModeTests
{
    /// <summary>Runs a script with a document that records what is added to it.</summary>
    private const string Host = """
        const added = [];
        globalThis.document = { createElement: name => ({ name }), head: { appendChild: e => added.push(e) } };
        const m = await import('./main.js');
        // The script does so as well, but does not tell when it is done.
        await import('./lazy.js');
        console.log(added.map(e => e.textContent ?? e.rel + ' ' + e.href.split('/').pop()).join('|'));
        """;

    private static TestProject CreateScript(string main = "import './a.css'; import { b } from './b.css'; export const name = b; import('./lazy.js');") => new(
        ("main.js", main),
        ("lazy.js", "import './a.css'; import './c.css';"),
        ("a.css", "@import 'https://example.com/x.css'; .a { background: url(./a.png) }"),
        ("b.css", "@import './nested.css'; .b { color: red }"), ("nested.css", ".n { color: red }"),
        ("c.css", ".c { color: red }"), ("a.png", "png"));

    private static TestProject CreatePage() => new(
        ("index.html", """<!doctype html><html><head><link rel="stylesheet" media="print" href="./page.css"><title>a</title></head><body><script type="module" src="./main.js"></script></body></html>"""),
        ("page.css", ".p::after { content: '</style>'; background: url(./a.png) }"),
        ("main.js", "import './a.css'; import { b } from './b.css'; console.log(b); import('./lazy.js');"),
        ("lazy.js", "import './a.css'; import './c.css';"),
        ("a.css", ".a { background: url(./a.png) }"), ("b.css", ".b { color: red }"),
        ("c.css", ".c { color: red }"), ("a.png", "png"));

    [Theory]
    [InlineData(CssMode.None)]
    [InlineData(CssMode.Link)]
    public async Task A_script_gets_a_file(CssMode mode)
    {
        foreach (var minify in new[] { false, true })
        {
            using var project = CreateScript();
            var files = await project.Bundle("main.js", new BundleOptions { Css = mode, Minify = minify });

            Assert.Equal(["lazy.css", "lazy.js", "main.css", "main.js"], files.Keys.Where(m => !m.EndsWith(".png") && !m.StartsWith("common")).Order(StringComparer.Ordinal));
            Assert.StartsWith("@import", files["main.css"]);
            Assert.True(files["main.css"].IndexOf(".a") < files["main.css"].IndexOf(".n_"));
            Assert.True(files["main.css"].IndexOf(".n_") < files["main.css"].IndexOf(".b_"));
            Assert.Contains($"./{files.Keys.Single(m => m.EndsWith(".png"))}", files["main.css"]);
            // The other one is loaded already.
            Assert.DoesNotContain(".a", files["lazy.css"]);
            Assert.Contains(".c", files["lazy.css"]);
            Assert.DoesNotContain("color", files["main.js"] + files["lazy.js"]);

            if (await project.Run(Host) is { } output)
            {
                Assert.Equal(mode == CssMode.Link ? "stylesheet main.css|stylesheet lazy.css" : "", output);
            }
        }
    }

    [Theory]
    [InlineData(CssMode.Style)]
    [InlineData(CssMode.Auto)]
    public async Task A_script_applies_its_styles(CssMode mode)
    {
        using var project = CreateScript();
        var files = await project.Bundle("main.js", new BundleOptions { Css = mode });
        Assert.DoesNotContain(files.Keys, m => m.EndsWith(".css"));

        if (await project.Run(Host) is { } output)
        {
            var styles = output.Split('|');
            Assert.Equal(3, styles.Length);
            Assert.Contains(".a{", styles[0]);
            Assert.Contains(".b_", styles[1]);
            Assert.Contains(".c{", styles[2]);
        }
    }

    [Theory]
    [InlineData(ModuleFormat.Esm, "import * as m from './main.js';")]
    [InlineData(ModuleFormat.CommonJs, "import { createRequire } from 'node:module'; import fs from 'node:fs'; const at = m => new URL(m, import.meta.url); fs.mkdirSync(at('x')); for (const f of fs.readdirSync(at('.'))) if (f.endsWith('.js')) fs.copyFileSync(at(f), at('x/' + f)); fs.writeFileSync(at('x/package.json'), '{}'); const m = createRequire(import.meta.url)('./x/main.js');")]
    [InlineData(ModuleFormat.Umd, "import { createRequire } from 'node:module'; import fs from 'node:fs'; const at = m => new URL(m, import.meta.url); fs.mkdirSync(at('x')); for (const f of fs.readdirSync(at('.'))) if (f.endsWith('.js')) fs.copyFileSync(at(f), at('x/' + f)); fs.writeFileSync(at('x/package.json'), '{}'); const m = createRequire(import.meta.url)('./x/main.js');")]
    public async Task A_script_exports_its_styles(ModuleFormat format, string import)
    {
        foreach (var main in new[]
        {
            "import './a.css'; import { b } from './b.css'; export const name = b; import('./lazy.js');",
            "require('./a.css'); require('./b.css'); exports.name = 'b'; import('./lazy.js');",
            "require('./b.css'); module.exports = class b {}; require('./lazy.js');",
        })
        {
            using var project = CreateScript(main);
            var files = await project.Bundle("main.js", new BundleOptions { Css = CssMode.Export, Format = format, Minify = true });
            Assert.DoesNotContain(files.Keys, m => m.EndsWith(".css"));

            var isDefault = format == ModuleFormat.Esm && !main.StartsWith("import");

            if (await project.Run($"{import} const x = {(isDefault ? "m.default" : "m")}; console.log(typeof x.name, x.styles.includes('.' + x.name + '{{'), ['.a', '.n', '.c', '/{files.Keys.Single(m => m.EndsWith(".png"))}'].every(m => x.styles.includes(m)));") is { } output)
            {
                Assert.Equal("string true true", output);
            }
        }
    }

    [Fact]
    public async Task A_page_links_the_styles_of_its_scripts()
    {
        using var project = CreatePage();
        var files = await project.Bundle("index.html", new BundleOptions { Css = CssMode.Link, PublicPath = "/x", EntryNames = "[name]-[hash]" });
        var css = files.Keys.Where(m => m.EndsWith(".css")).Order(StringComparer.Ordinal).ToList();
        var html = files["index.html"];

        Assert.Equal(["lazy", "main", "page"], css.Select(m => m.Split('-')[0]));
        Assert.Contains($"href=\"/x/{css[2]}\"", html);
        Assert.Contains($"<link rel=\"stylesheet\" href=\"/x/{css[1]}\">", html);
        Assert.DoesNotContain(css[0], html);
        Assert.Contains($"/x/{css[0]}", files.Single(m => m.Key.StartsWith("lazy") && m.Key.EndsWith(".js")).Value);
        Assert.DoesNotContain(".css", files.Single(m => m.Key.StartsWith("main") && m.Key.EndsWith(".js")).Value.Replace("b.css", "").Replace("a.css", "").Replace("main.js?css", ""));
    }

    [Fact]
    public async Task A_page_contains_the_styles()
    {
        using var project = CreatePage();
        var files = await project.Bundle("index.html", new BundleOptions { Css = CssMode.Style, Minify = true });
        var html = files["index.html"];

        Assert.DoesNotContain(files.Keys, m => m.EndsWith(".css"));
        Assert.DoesNotContain("<link", html);
        Assert.Contains("<style media=print>.p", html.Replace("\"", ""));
        Assert.Equal(2, html.Split("</style>").Length - 1);
        Assert.Contains($"./{files.Keys.Single(m => m.EndsWith(".png"))}", html);
        Assert.Contains(".b_", html);
        Assert.DoesNotContain(".c{", html);
        Assert.DoesNotContain("createElement", files["main.js"]);
        Assert.Contains(".c{", files["lazy.js"]);
        Assert.DoesNotContain(".a{", files["lazy.js"]);
    }

    [Fact]
    public async Task A_page_without_references()
    {
        using var project = CreatePage();
        var files = await project.Bundle("index.html", new BundleOptions { Css = CssMode.None });

        Assert.Equal(["lazy.css", "main.css", "page.css"], files.Keys.Where(m => m.EndsWith(".css")).Order(StringComparer.Ordinal));
        // That one is written by hand.
        Assert.Single(files["index.html"].Split("stylesheet").Skip(1));
        Assert.DoesNotContain("createElement", files["main.js"] + files["lazy.js"]);
    }

    [Fact]
    public async Task The_script_of_a_page_exports_its_styles()
    {
        using var project = CreatePage();
        var files = await project.Bundle("index.html", new BundleOptions { Css = CssMode.Export });

        Assert.Equal(["page.css"], files.Keys.Where(m => m.EndsWith(".css")));
        Assert.Matches("export \\{[^}]*styles", files["main.js"]);
        Assert.DoesNotContain("createElement", files["main.js"] + files["lazy.js"]);
    }

    [Fact]
    public async Task Pages_share_a_script()
    {
        using var project = new TestProject(
            ("index.html", "<!doctype html><a href=\"./other.html\">x</a><script type=\"module\" src=\"./a.js\"></script><script type=\"module\" src=\"./b.js\"></script>"),
            ("other.html", "<!doctype html><script type=\"module\" src=\"./a.js\"></script>"),
            ("a.js", "import './a.css'; console.log(1);"), ("b.js", "import './a.css'; import './b.css'; console.log(2);"),
            ("a.css", ".a { color: red }"), ("b.css", ".b { color: red }"));
        var files = await project.Bundle("index.html", new BundleOptions { Css = CssMode.Link });

        Assert.Equal(["a.css", "b.css"], files.Keys.Where(m => m.EndsWith(".css")).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(".a", files["b.css"]);
        Assert.Matches("a\\.css.*b\\.css", files["index.html"]);
        Assert.Contains("a.css", files["other.html"]);
        Assert.DoesNotContain("b.css", files["other.html"]);
    }

    [Fact]
    public async Task An_existing_export_is_kept()
    {
        using var project = CreateScript("import './a.css'; export const styles = 'mine';");
        await project.Bundle("main.js", new BundleOptions { Css = CssMode.Export });

        if (await project.Run("import { styles } from './main.js'; console.log(styles);") is { } output)
        {
            Assert.Equal("mine", output);
        }
    }
}
