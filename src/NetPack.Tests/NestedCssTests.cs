namespace NetPack.Tests;

using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NetPack.Graph;
using Xunit;

public class NestedCssTests
{
    [Fact]
    public async Task Nested_rules_in_many_files_can_be_parsed_in_parallel()
    {
        var styles = Enumerable.Range(0, 60).Select(i => ($"s{i}.css", $".a{i} {{ color: red; &:hover {{ color: blue; }} }}")).ToArray();
        using var project = new TestProject([("index.html", string.Concat(styles.Select(m => $"<link rel=\"stylesheet\" href=\"{m.Item1}\">"))), .. styles]);

        for (var i = 0; i < 15; i++)
        {
            var result = await Bundler.BundleAsync(project.PathOf("index.html"));
            Assert.Empty(result.Messages);
            Assert.Equal(60, result.Outputs.Where(m => m.Key.EndsWith(".css")).Sum(m => Encoding.UTF8.GetString(m.Value).Split(":hover").Length - 1));
        }
    }

    [Theory]
    [InlineData(".a { top: 0; &:hover { top: 1px } }", ".a{top:0;&:hover{top:1px}}")]
    [InlineData(".a { .b { .c { top: 1px } } }", ".a{.b{.c{top:1px}}}")]
    [InlineData(".a { top: 0; a:hover { top: 1px } div { top: 2px } }", ".a{top:0;a:hover{top:1px}div{top:2px}}")]
    [InlineData(".a { > .b { top: 1px } + .c { top: 2px } }", ".a{&>.b{top:1px}&+.c{top:2px}}")]
    [InlineData(".a { top: 0; .b { top: 1px } left: 0 }", ".a{top:0;.b{top:1px}left:0}")]
    [InlineData(".a { @media print { top: 0; .b { top: 1px } } }", ".a{@mediaprint{top:0;.b{top:1px}}}")]
    [InlineData(".a { @supports (top: 0) { top: 0 } }", ".a{@supports(top:0){top:0}}")]
    [InlineData(".a { @container (min-width: 1px) { top: 0 } }", ".a{@container(min-width:1px){top:0}}")]
    [InlineData(".a { @layer x { top: 0 } }", ".a{@layerx{top:0}}")]
    [InlineData(".a { @starting-style { top: 0 } }", ".a{@starting-style{top:0}}")]
    [InlineData("@media print { .a { top: 0; .b { top: 1px } } }", "@mediaprint{.a{top:0;.b{top:1px}}}")]
    [InlineData("@layer x { .a { top: 0; .b { top: 1px } } }", "@layerx{.a{top:0;.b{top:1px}}}")]
    public void Nested_rules_are_written_once_and_in_place(string css, string expected)
    {
        Assert.Equal(expected, Compact(CssWriter.Print(CssWriter.Parse(css), true)));
        Assert.Equal(expected, Compact(CssWriter.Print(CssWriter.Parse(css), false)));
    }

    [Fact]
    public void Class_names_are_hashed_in_nested_rules()
    {
        var (map, css) = CssModules.Rewrite(CssWriter.Parse("""
            .a::before { top: 0; @media print { top: 1px } }
            .b { > .c { top: 0 } @container (min-width: 1px) { .d & { top: 0 } } left: 0 }
            """), "a.module.css", true);

        Assert.Equal(["a", "b", "c", "d"], map.Keys.Order());
        // An `&` around the declarations would not match the pseudo-element.
        Assert.Equal(
            $".{map["a"]}::before{{top:0;@mediaprint{{top:1px}}}}.{map["b"]}{{&>.{map["c"]}{{top:0}}@container(min-width:1px){{.{map["d"]}&{{top:0}}}}left:0}}",
            Compact(css));
    }

    [Fact]
    public void Scope_applies_to_the_outer_rule_only()
    {
        var css = CssModules.ApplyScope(CssWriter.Parse(".a { top: 0; @media print { left: 0 } .b { top: 1px } }"), "[data-v-1]");

        Assert.Equal(".a[data-v-1]{top:0;@mediaprint{left:0}.b{top:1px}}", Compact(css));
    }

    [Fact]
    public async Task Files_are_found_in_nested_rules()
    {
        using var project = new TestProject(
            ("index.html", "<link rel=\"stylesheet\" href=\"app.css\">"),
            ("app.css", ".a { top: 0; div { background: url(./x.png) } @container (min-width: 1px) { background: url(./y.png) } }"),
            ("x.png", "X"), ("y.png", "Y"));
        var css = (await project.Bundle("index.html"))["app.css"];

        Assert.Matches(@"url\(""\./x\.\w{6,}\.png""\)", css);
        Assert.Matches(@"url\(""\./y\.\w{6,}\.png""\)", css);
    }

    // Declarations of a size within a nested at-rule must not turn them into a rule for `&`.
    [Fact]
    public async Task Sized_images_in_nested_declarations_stay_declarations()
    {
        using var project = new TestProject(
            ("index.html", "<link rel=\"stylesheet\" href=\"app.css\">"),
            ("app.css", ".a::before { @media print { background-image: url(./x.png); background-size: 10px 10px } }"),
            ("x.png", "X"));
        var css = Compact((await project.Bundle("index.html"))["app.css"]);

        Assert.Contains("@mediaprint{background-image:url(", css);
        Assert.DoesNotContain("&", css);
    }

    private static string Compact(string css) => Regex.Replace(css, @"\s+", "");
}
