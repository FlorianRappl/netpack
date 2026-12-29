namespace NetPack.Tests;

using System.Text;
using NetPack.Graph;
using NetPack.Graph.Bundles;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using Xunit;

/// <summary>
/// The modules of a large bundle are lowered, mangled and printed side by side. Nothing of
/// that may be visible in the output. The mini projects are all too small for this, thus
/// these here use one that is split into several ranges.
/// </summary>
public class ParallelRenderingTests
{
    private const int Modules = 60;

    [Theory]
    [InlineData(ModuleFormat.Esm, true)]
    [InlineData(ModuleFormat.Esm, false)]
    [InlineData(ModuleFormat.CommonJs, true)]
    [InlineData(ModuleFormat.Umd, true)]
    [InlineData(ModuleFormat.Umd, false)]
    [InlineData(ModuleFormat.SystemJs, true)]
    public async Task A_large_bundle_is_valid_and_always_the_same(ModuleFormat format, bool minify)
    {
        var options = new OutputOptions { IsReloading = false, Format = format, IsOptimizing = minify, SourceMaps = SourceMapMode.Linked };
        var (code, map) = await Render(options);
        var (again, mapAgain) = await Render(options);

        Assert.Empty(Parser.ParseModule(code, "out.js", new ParserOptions { Tolerant = true }).Diagnostics);
        Assert.Equal(code, again);
        Assert.Equal(map, mapAgain);

        // In the order of the modules, no matter which one was done first.
        var positions = Enumerable.Range(0, Modules).Select(i => code.IndexOf($"\"text of {i}.\"", StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order(), positions);
    }

    [Fact]
    public void Ranges_cover_everything_in_order()
    {
        var items = Enumerable.Range(0, 1000).ToList();
        var ranges = WorkRanges.Split(items, _ => 1024);

        Assert.True(ranges.Count > 1);
        Assert.Equal(items, WorkRanges.Run(ranges, items.GetRangeOf).SelectMany(m => m));
        Assert.Single(WorkRanges.Split(items, _ => 1));
        Assert.Empty(WorkRanges.Split(new List<int>(), _ => 1));
    }

    [Fact]
    public void An_error_in_a_range_is_passed_on_as_it_is()
    {
        var ranges = WorkRanges.Split(Enumerable.Range(0, 1000).ToList(), _ => 1024);
        Assert.Throws<FormatException>(() => WorkRanges.Run<int>(ranges, _ => throw new FormatException()));
    }

    [Fact]
    public void Nodes_can_be_added_from_many_threads()
    {
        var nodes = Enumerable.Range(0, 5000).Select(i => new NetPack.Graph.Node($"/{i}.js", 0)).ToArray();
        var collection = new NodeCollection();

        Parallel.ForEach(nodes, node =>
        {
            collection.Add(node);
            Assert.DoesNotContain(null, collection);
        });

        Assert.Equal(nodes.Length, collection.Count);
        Assert.Equal(nodes.ToHashSet(), collection.ToHashSet());
    }

    [Fact]
    public void A_name_is_the_same_string_but_never_another_name()
    {
        var names = Enumerable.Range(0, 20000).Select(i => $"n{i}").Append("while").Append(new string('x', 100)).ToArray();

        foreach (var name in names.Concat(names))
        {
            var entry = NameTable.Current.Get(name);
            Assert.Equal(name, entry.Name);
            Assert.Equal(Keywords.Classify(name), entry.Kind);
        }

        Assert.Same(NameTable.Current.Get("abc").Name, NameTable.Current.Get("abc").Name);
    }

    [Theory]
    [InlineData("'plain'", "plain")]
    [InlineData("''", "")]
    [InlineData("'\\n'", "\n")]
    [InlineData("'a\\u0062c'", "abc")]
    [InlineData("'\\\na'", "a")]
    public void Strings_keep_their_value_and_their_raw_text(string raw, string value)
    {
        var file = Parser.ParseModule($"x({raw});", "a.js");
        var call = Assert.IsType<CallExpression>(Assert.IsType<ExpressionStatement>(file.Body[0]).Expression);
        var literal = Assert.IsType<StringLiteral>(call.Arguments[0]);

        Assert.Equal(value, literal.Value);
        Assert.Equal(raw, literal.Raw);
    }

    private static async Task<(string Code, string Map)> Render(OutputOptions options)
    {
        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);

        try
        {
            File.WriteAllText(Path.Combine(dir, "package.json"), "{}");
            var entry = new StringBuilder();

            for (var i = 0; i < Modules; i++)
            {
                var source = new StringBuilder($"export const text = 'text of {i}.';\nexport function get(first, second) {{\n  let {{ length }} = first;\n");

                for (var j = 0; j < 80; j++)
                {
                    source.Append($"  if (length > {j}) {{ const local{j} = second + {j}; first.push(local{j}, length); }}\n");
                }

                File.WriteAllText(Path.Combine(dir, $"m{i}.js"), source.Append("  return first;\n}\n").ToString());
                entry.Append($"import {{ text as t{i}, get as g{i} }} from './m{i}.js';\nconsole.log(t{i}, g{i}([], {i}));\n");
            }

            var file = Path.Combine(dir, "main.js");
            File.WriteAllText(file, entry.ToString());

            using var graph = await Traverse.From(file, [], []);
            var bundle = graph.Context.Bundles.Values.OfType<JsBundle>().First(b => b.IsPrimary);
            var code = bundle.Stringify(options);
            // The folder is another one each time.
            return (code, Encoding.UTF8.GetString(bundle.SourceMap!).Replace(Path.GetFileName(dir), "dir"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

file static class ListExtensions
{
    public static List<int> GetRangeOf(this List<int> items, Range range) => items[range];
}
