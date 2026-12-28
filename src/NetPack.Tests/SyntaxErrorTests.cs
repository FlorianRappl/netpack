namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Syntax;
using Xunit;

/// <summary>
/// For tests that look at what is printed. There is only one console, so nothing else may
/// run at the same time.
/// </summary>
[CollectionDefinition("console", DisableParallelization = true)]
public class ConsoleCollection;

/// <summary>A mistake in a file has to be reported, along with where it is.</summary>
[Collection("console")]
public class SyntaxErrorTests
{
    private static async Task<string> GetErrors(bool quiet, params (string, string)[] files)
    {
        using var project = new TestProject(files);
        var original = Console.Error;
        var writer = new StringWriter();
        Console.SetError(TextWriter.Synchronized(writer));

        try
        {
            using var graph = await Traverse.From(project.PathOf(files[0].Item1), [], [], quiet: quiet);
            Assert.NotEmpty(graph.Context.Bundles);
        }
        finally
        {
            Console.SetError(original);
        }

        return writer.ToString().ReplaceLineEndings("\n").Replace(project.Source, "").Replace('\\', '/');
    }

    [Fact]
    public async Task Names_the_file_and_shows_the_line()
    {
        var errors = await GetErrors(quiet: false,
            ("main.js", "import './other.js';\nconsole.log('fine');"),
            ("other.js", "const a = 1;\n\tconst x = ;\nconst b = 2;"));

        Assert.Contains("""
            [netpack] error: Unexpected token ';'.
               --> /other.js:2:12
                  1 | const a = 1;
             >    2 |  const x = ;
                    |            ^
                  3 | const b = 2;
            """.ReplaceLineEndings("\n"), errors);
        Assert.DoesNotContain("main.js", errors);
    }

    [Theory]
    [InlineData("a.js", "function f( {\n")]
    [InlineData("a.js", "const s = \"abc\nlet y = 1;")]
    [InlineData("a.js", "<<<<<<< HEAD\nconst a = 1;")]
    [InlineData("a.js", "const t = `abc${")]
    [InlineData("a.js", "const r = /abc")]
    [InlineData("a.js", "/* never closed")]
    [InlineData("a.js", "class A { constructor( }")]
    [InlineData("a.js", "const a = 1 +")]
    [InlineData("a.js", ")")]
    [InlineData("a.jsx", "const e = <div><span></div>;")]
    [InlineData("a.jsx", "const e = <div")]
    [InlineData("a.ts", "type A = { a: string")]
    [InlineData("a.ts", "interface A { a: string")]
    [InlineData("a.ts", "enum A { B, C")]
    public async Task Reports_every_kind_of_mistake(string name, string source)
        => Assert.Contains($"--> /{name}:", await GetErrors(quiet: false, (name, source)));

    [Theory]
    [InlineData("a.js", "")]
    [InlineData("a.js", "#!/usr/bin/env node\nconsole.log(1)")]
    [InlineData("a.js", "\uFEFFconsole.log(1)")]
    [InlineData("a.ts", "interface A { a: string }\ndeclare module 'x' { export const y: number }")]
    [InlineData("a.jsx", "const e = <div>a &nbsp; {/* b */}</div>;")]
    [InlineData("a.ts", "f(a! / b, new C! / 2, a!\n/ b, a!.b! / 1); const c = !/x/.test(d);")]
    [InlineData("a.tsx", "const e = [<A<string>/>, <A<string> />];")]
    public async Task Says_nothing_if_all_is_fine(string name, string source)
        => Assert.Equal("", await GetErrors(quiet: false, (name, source)));

    [Fact]
    public async Task Says_nothing_when_quiet() => Assert.Equal("", await GetErrors(quiet: true, ("a.js", "const x = ;")));

    [Fact]
    public void Only_shows_the_relevant_part_of_a_long_line()
    {
        var source = $"{new string('a', 5000)} !!; {new string('b', 5000)}";
        var text = new Diagnostic("Test", 5001, 1, 5002).FormatWithSource(source).ReplaceLineEndings("\n").Split('\n');
        var line = Array.FindIndex(text, m => m.Contains("!!;"));

        Assert.True(line > 0);
        Assert.All(text, m => Assert.True(m.Length < 160));
        Assert.Equal('!', text[line][text[line + 1].IndexOf('^')]);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(99, 1)]
    [InlineData(0, 0)]
    public void Copes_with_a_position_outside_of_the_source(int line, int column)
        => Assert.Contains("error: Test", new Diagnostic("Test", 0, line, column).FormatWithSource("a\nb", "x.js"));
}
