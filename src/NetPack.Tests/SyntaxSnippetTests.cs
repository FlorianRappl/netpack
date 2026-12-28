namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using NetPack.Syntax.Minifier;
using NetPack.Syntax.Printer;
using Xunit;

/// <summary>
/// Goes through the snippets in the <c>Syntax</c> folder, one per line (with <c>⏎</c> for a
/// line break). These are the things that are easy to get wrong: they need parentheses, a
/// space, a semicolon, or look like something else at first.
/// </summary>
public class SyntaxSnippetTests
{
    private static readonly ParserOptions JavaScript = new() { Tolerant = true, Jsx = false, TypeScript = false };

    private static string[] Read(string name)
        => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Syntax", name))
            .Where(m => m.Trim().Length > 0)
            .Select(m => m.Replace('⏎', '\n'))
            .ToArray();

    public static TheoryData<int> JavaScriptSnippets() => [.. Enumerable.Range(0, Read("javascript.txt").Length)];

    public static TheoryData<int> TypeScriptSnippets() => [.. Enumerable.Range(0, Read("typescript.txt").Length)];

    private static string Mangle(string source)
    {
        var module = Parser.ParseModule(source, "a.js", JavaScript);
        new Mangler().Process(module);
        return JsPrinter.Print(module, PrinterOptions.Compact);
    }

    [Theory]
    [MemberData(nameof(JavaScriptSnippets))]
    public void Printing_does_not_change_the_meaning(int index)
    {
        var source = Read("javascript.txt")[index];
        var module = Parser.ParseModule(source, "a.js", JavaScript);
        Assert.Empty(module.Diagnostics);
        var shape = AstShape.Describe(module);

        foreach (var options in new[] { PrinterOptions.Pretty, PrinterOptions.Compact })
        {
            var text = JsPrinter.Print(module, options);
            var again = Parser.ParseModule(text, "b.js", JavaScript);
            Assert.True(again.Diagnostics.Count == 0, text);
            Assert.Equal(shape, AstShape.Describe(again));
            Assert.Equal(text, JsPrinter.Print(again, options));
        }
    }

    [Theory]
    [MemberData(nameof(JavaScriptSnippets))]
    public void A_copy_is_the_same_but_independent(int index)
    {
        var module = Parser.ParseModule(Read("javascript.txt")[index], "a.js", JavaScript);
        var nodes = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        var copy = AstCloner.Clone(module, (original, copied) =>
        {
            Assert.NotSame(original, copied);
            Assert.Equal((original.Start, original.End), (copied.Start, copied.End));
            nodes.Add(original);
        });
        var expected = JsPrinter.Print(module, PrinterOptions.Compact);

        Assert.Equal(AstShape.Describe(module), AstShape.Describe(copy));
        new Mangler().Process(copy);
        copy.Body.Clear();
        Assert.Equal(expected, JsPrinter.Print(module, PrinterOptions.Compact));
        Assert.True(nodes.Count >= module.Body.Count);
    }

    [Theory]
    [MemberData(nameof(TypeScriptSnippets))]
    public void Nothing_is_left_of_the_types(int index)
    {
        var source = Read("typescript.txt")[index];
        var module = Parser.ParseModule(source, "a.ts", ParserOptions.ForFile("a.ts"));
        Assert.True(module.Diagnostics.Count == 0, source);
        var text = JsPrinter.Print(module, PrinterOptions.Compact);
        var again = Parser.ParseModule(text, "a.js", JavaScript);
        Assert.True(again.Diagnostics.Count == 0, text);
        Assert.Equal(text.Replace("import {} from ", "import "), JsPrinter.Print(again, PrinterOptions.Compact));
    }

    /// <summary>
    /// The recorded output has been compared to that of TypeScript. Set
    /// <c>NETPACK_UPDATE_SNAPSHOTS=1</c> to record it anew.
    /// </summary>
    [Fact]
    public void TypeScript_output_is_as_recorded()
    {
        var actual = Read("typescript.txt")
            .Select(m => JsPrinter.Print(Parser.ParseModule(m, "a.ts", ParserOptions.ForFile("a.ts")), PrinterOptions.Compact).Trim().Replace('\n', '⏎'))
            .ToArray();

        if (Environment.GetEnvironmentVariable("NETPACK_UPDATE_SNAPSHOTS") == "1")
        {
            File.WriteAllLines(Path.Combine(GetSourceFolder(), "Syntax", "typescript.expected.txt"), actual);
            return;
        }

        Assert.Equal(File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Syntax", "typescript.expected.txt")), actual);
    }

    [Fact]
    public async Task Node_accepts_what_is_printed()
    {
        var sources = new List<string>();

        foreach (var (name, options) in new[] { ("javascript.txt", JavaScript), ("typescript.txt", ParserOptions.ForFile("a.ts")) })
        {
            foreach (var snippet in Read(name))
            {
                if (snippet.Contains('@') || snippet.Contains("accessor z"))
                {
                    continue; // Node knows neither decorators nor what comes with them
                }

                var module = Parser.ParseModule(snippet, "a.js", options);
                var text = JsPrinter.Print(module, PrinterOptions.Compact);
                sources.AddRange([JsPrinter.Print(module, PrinterOptions.Pretty), text, Mangle(text)]);
            }
        }

        var file = Path.GetTempFileName();

        try
        {
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(sources));

            if (await NodeProcess.RunAsync(Path.Combine(AppContext.BaseDirectory, "Syntax", "check.cjs"), file) is { } printed)
            {
                Assert.Equal("", string.Join("\n", printed.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(m => $"{m}\n    {sources.ElementAtOrDefault(int.TryParse(m.Split(':')[0], out var i) ? i : -1)}")));
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static string GetSourceFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
