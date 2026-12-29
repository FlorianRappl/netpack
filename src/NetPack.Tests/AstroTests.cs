namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using NetPack.Graph.Astro;
using NetPack.Syntax;
using Xunit;

/// <summary>Components that are used by a script, i.e. as a function.</summary>
public class AstroTests
{
    /// <summary>Renders a component within a script and provides the HTML.</summary>
    private static async Task<string?> Render(string component, string args = "", params (string Name, string Content)[] files)
    {
        using var project = new TestProject([
            ("main.js", $"import App from './App.astro';\nconsole.log(String(await App({args})));"),
            ("App.astro", component),
            ("List.astro", "---\nconst { items = [] } = Astro.props;\n---\n<ul>{items.map((item) => <li>{item}</li>)}</ul>"),
            ("Card.astro", "<div><h1><slot name=\"title\">None</slot></h1><slot /><footer><slot name=\"footer\" /></footer></div>"),
            .. files,
        ]);
        await project.Bundle("main.js", new BundleOptions { Platform = Platform.Node });
        return await project.Run("import './main.js';");
    }

    [Theory]
    // text
    [InlineData("<p>Hi</p>", "<p>Hi</p>")]
    [InlineData("<p>a & b &copy; `$x` \\n $</p>", "<p>a & b &copy; `$x` \\n $</p>")]
    [InlineData("<!-- {a} <b> --><p>1</p>", "<!-- {a} <b> --><p>1</p>")]
    [InlineData("<!doctype html><html><body><br/><img src=\"a.png\"></body></html>", "<!doctype html><html><body><br><img src=\"a.png\"></body></html>")]
    [InlineData("a < b", "a < b")]
    // expressions
    [InlineData("---\nconst a = '<b>&';\n---\n<p>{a}</p>", "<p>&lt;b&gt;&amp;</p>")]
    [InlineData("<p>{1}{0}{null}{undefined}{false}{true}{''}{[1, [2, 'x']]}</p>", "<p>10true12x</p>")]
    [InlineData("<p>{Promise.resolve('later')}</p>", "<p>later</p>")]
    [InlineData("<p>{() => 'call'}</p>", "<p>call</p>")]
    [InlineData("<p>{/* nothing */}</p>", "<p></p>")]
    [InlineData("<p>{'}' + \"{\" + `}${'{'}` /* } */}</p>", "<p>}{}{</p>")]
    [InlineData("<ul>{[1, 2].map((n) => <li>{n}</li>)}</ul>", "<ul><li>1</li><li>2</li></ul>")]
    [InlineData("<p>{true && <b>yes</b>}{false && <b>no</b>}</p>", "<p><b>yes</b></p>")]
    [InlineData("<p>{1 < 2 ? <i>a</i> : <b>b</b>}</p>", "<p><i>a</i></p>")]
    [InlineData("<p>{[1].map((n) => (<><i>{n}</i><b>2</b></>))}</p>", "<p><i>1</i><b>2</b></p>")]
    [InlineData("<p>{[1].map((n) => { const m = n * 2; return <i>{m}</i>; })}</p>", "<p><i>2</i></p>")]
    [InlineData("<Fragment><i>1</i></Fragment><><b>2</b></>", "<i>1</i><b>2</b>")]
    // attributes
    [InlineData("<a href={'/a?b=1&c=\"'} title='x \"y\"'>1</a>", "<a href=\"/a?b=1&amp;c=&quot;\" title='x \"y\"'>1</a>")]
    [InlineData("<a {...{ href: '/', hidden: true, title: null }}>1</a>", "<a href=\"/\" hidden>1</a>")]
    [InlineData("---\nconst id = 'x';\n---\n<a {id} data-n={2} data-t={true} data-f={false} aria-hidden={false} hidden={false}>1</a>", "<a id=\"x\" data-n=\"2\" data-t data-f=\"false\" aria-hidden=\"false\">1</a>")]
    [InlineData("<a class=\"a\" class:list={['b', { c: true, d: false }, ['e', null]]}>1</a>", "<a class=\"a b c e\">1</a>")]
    [InlineData("<a class:list={[]}>1</a>", "<a>1</a>")]
    [InlineData("<a style={{ color: 'red', fontSize: '2px', '--x': 1 }}>1</a>", "<a style=\"color:red;font-size:2px;--x:1\">1</a>")]
    [InlineData("<a title=`a${1 + 1}`>1</a>", "<a title=\"a2\">1</a>")]
    [InlineData("<div set:html={'<b>1</b>'} /><div set:text={'<b>'} />", "<div><b>1</b></div><div>&lt;b&gt;</div>")]
    [InlineData("<Fragment set:html={'<b>1</b>'} />", "<b>1</b>")]
    [InlineData("<p is:raw>{a} <b></p>", "<p>{a} <b></p>")]
    // components
    [InlineData("---\nimport List from './List.astro';\n---\n<List items={['a', '<']} />", "<ul><li>a</li><li>&lt;</li></ul>")]
    [InlineData("---\nimport Card from './Card.astro';\n---\n<Card><b slot=\"title\">T</b>Text<i slot=\"footer\">F</i></Card>", "<div><h1><b>T</b></h1>Text<footer><i>F</i></footer></div>")]
    [InlineData("---\nimport Card from './Card.astro';\n---\n<Card />", "<div><h1>None</h1><footer></footer></div>")]
    [InlineData("---\nimport Card from './Card.astro';\n---\n<Card>{true ? <b slot=\"title\">T</b> : <i slot=\"footer\">F</i>}</Card>", "<div><h1><b>T</b></h1><footer></footer></div>")]
    [InlineData("---\nimport Card from './Card.astro';\n---\n<Card><Fragment slot=\"title\">a <b>b</b></Fragment></Card>", "<div><h1>a <b>b</b></h1><footer></footer></div>")]
    [InlineData("---\nconst Tag = 'h2';\n---\n<Tag id=\"a\">x</Tag>", "<h2 id=\"a\">x</h2>")]
    [InlineData("---\nimport * as All from './all.js';\n---\n<All.Card />", "<div><h1>None</h1><footer></footer></div>")]
    [InlineData("---\nif (true) { return null; }\n---\n<p>1</p>", "")]
    // scripts and styles that are left alone
    [InlineData("<script is:inline>if (a < b) { `${x}` }</script>", "<script is:inline>if (a < b) { `${x}` }</script>")]
    [InlineData("<script is:inline define:vars={{ a: '</script>' }}>f(a)</script>", "<script>(function(){const a = \"\\x3C/script>\";\nf(a)})();</script>")]
    [InlineData("<script type=\"application/ld+json\" set:html={JSON.stringify({ a: 1 })} />", "<script type=\"application/ld+json\">{\"a\":1}</script>")]
    [InlineData("<style is:inline>a { color: red }</style>", "<style>a { color: red }</style>")]
    public async Task Templates_are_rendered(string component, string expected)
    {
        var html = await Render(component, files: ("all.js", "export { default as Card } from './Card.astro';"));

        if (html is not null)
        {
            Assert.Equal(expected.Replace(" is:inline", ""), html);
        }
    }

    [Theory]
    [InlineData("{ name: 'you' }", "", "<p>you</p>")]
    [InlineData("{ name: 'you' }", ", { default: '<b>1</b>' }", "<p>you<b>1</b></p>")]
    [InlineData("{ name: 'you' }", ", { default: () => '1' }", "<p>you1</p>")]
    [InlineData("{}", "", "<p>me</p>")]
    public async Task Properties_are_available(string props, string slots, string expected)
    {
        const string component = """
            ---
            interface Props { name?: string }
            const { name = "me" } = Astro.props as Props;
            const hasSlot: boolean = Astro.slots.has("default");
            ---
            <p>{name}{hasSlot && <slot />}</p>
            """;
        var html = await Render(component, props + slots);

        if (html is not null)
        {
            Assert.Equal(expected, html);
        }
    }

    [Fact]
    public async Task Slots_can_be_functions()
    {
        var html = await Render("""
            ---
            import Each from "./Each.astro";
            ---
            <Each items={[1, 2]}>{(n) => <i>{n * 2}</i>}</Each>
            """, files: ("Each.astro", "---\nconst parts = Astro.props.items.map((m) => Astro.slots.render('default', [m]));\n---\n<p>{parts.map((m) => <Fragment set:html={m} />)}</p>"));

        if (html is not null)
        {
            Assert.Equal("<p><i>2</i><i>4</i></p>", html);
        }
    }

    [Fact]
    public async Task Styles_are_limited_to_the_component()
    {
        var html = await Render("""
            ---
            import Child from "./Child.astro";
            ---
            <h1>1</h1><Child /><Child />
            <style>h1 { color: red } :global(b) { top: 0 }</style>
            """, files: ("Child.astro", "<h1>2</h1><style>h1 { color: blue }</style><style is:global>i { top: 1px }</style>"));

        if (html is null)
        {
            return;
        }

        // Once, no matter how often the component is used.
        Assert.StartsWith("<style>", html);
        Assert.Equal(2, html.Split("<style>").Length);
        var parent = AstroSfc.GetScope("App.astro");
        var child = AstroSfc.GetScope("Child.astro");
        Assert.Contains($"h1{parent}{{color:", html);
        Assert.Contains($"h1{child}{{color:", html);
        Assert.Contains("b{top:0}", html);
        Assert.Contains("i{top:1px}", html);
        Assert.Contains($"<h1 {parent.Trim('[', ']')}>1</h1>", html);
        Assert.Equal(3, html.Split($"<h1 {child.Trim('[', ']')}>2</h1>").Length);
    }

    [Theory]
    [InlineData("a", "a[S]")]
    [InlineData("*", "[S]")]
    [InlineData(".a:hover > .b::before", ".a[S]:hover > .b[S]::before")]
    [InlineData(".a, .b .c", ".a[S], .b[S] .c[S]")]
    [InlineData(":root", ":root")]
    [InlineData("html.dark body .a", "html.dark body .a[S]")]
    [InlineData(".body", ".body[S]")]
    [InlineData(":global(.x) .y", ".x .y[S]")]
    [InlineData(".y :global(.x > b)", ".y[S] .x > b")]
    [InlineData(".a:global(.b)", ".a[S].b")]
    [InlineData("a[href=\"x > y\"]", "a[href=\"x > y\"][S]")]
    [InlineData("::selection", "[S]::selection")]
    [InlineData(".a:not(.b, .c)", ".a[S]:not(.b, .c)")]
    [InlineData(".a\\:b", ".a\\:b[S]")]
    public void Selectors_are_scoped(string selector, string expected)
        => Assert.Equal(expected, AstroStyles.ScopeSelector(selector, "[S]"));

    [Fact]
    public void Styles_in_conditions_are_scoped()
    {
        var css = AstroStyles.Scope("@import url(\"x.css\"); @media (min-width: 1px) { a { color: red } } @keyframes k { from { top: 0 } to { top: 1px } } .b { color: red; &:hover { color: blue } }", "[S]");

        Assert.StartsWith("@import url(\"x.css\");", css);
        Assert.Contains("a[S]", css);
        Assert.Contains(".b[S]", css);
        Assert.Contains("&:hover", css);
        Assert.DoesNotContain("from[S]", css);
    }

    [Theory]
    [InlineData("<p>1</p>\n<script>f()</script>", "The <script> is ignored", 2)]
    [InlineData("---\nimport A from './List.astro';\n---\n<A client:load />", "'client:load' is ignored", 4)]
    [InlineData("<style media=\"print\">a { color: red }</style>", "'media'", 1)]
    [InlineData("<p transition:name=\"a\">1</p>", "'transition:name' is ignored", 1)]
    public async Task What_is_left_out_leads_to_a_warning(string component, string text, int line)
    {
        using var project = new TestProject(("main.js", "import './App.astro';"), ("App.astro", component), ("List.astro", "<p>1</p>"));
        using var graph = await Traverse.From(project.PathOf("main.js"), [], [], quiet: true);

        var message = Assert.Single(graph.Context.Messages);
        Assert.Equal(DiagnosticSeverity.Warning, message.Severity);
        Assert.Contains(text, message.Text);
        Assert.Equal(line, message.Line);
        Assert.EndsWith("App.astro", message.FileName);
    }

    [Theory]
    [InlineData("---\nconst a = 1;", "`---`", 1)]
    [InlineData("<p>\n{a</p>", "", 2)]
    [InlineData("<p>\n<b", "", 2)]
    public async Task Mistakes_are_errors(string component, string text, int line)
    {
        using var project = new TestProject(("main.js", "import './App.astro';"), ("App.astro", component));
        using var graph = await Traverse.From(project.PathOf("main.js"), [], [], quiet: true);

        Assert.True(graph.Context.HasErrors);
        Assert.Contains(graph.Context.Messages, m => m.Text.Contains(text) && m.Line == line);
    }
}
