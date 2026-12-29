namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using NetPack;
using NetPack.Syntax;
using Xunit;

/// <summary>
/// Bundles what actually ships on npm, and runs the result in a DOM (jsdom). What it prints
/// is compared to a file next to the entry point. This is what tests with a few handwritten
/// lines cannot provide: a package may contain anything.
///
/// There is a script per package in <c>corpus/entries</c>, and applications in
/// <c>corpus/apps</c> that are used by their <c>check.mjs</c> like by somebody with a
/// browser. The one in <c>corpus/pnpm</c> has its packages installed by pnpm, i.e. cannot
/// see those that it does not mention. The one in <c>corpus/svelte4</c> is there because of
/// another version of Svelte.
/// </summary>
[Trait("Category", "Corpus")]
public class CorpusTests
{
    /// <summary>The names of the entry points, relative to the corpus.</summary>
    public static IEnumerable<string> Entries =>
    [
        .. Directory.GetFiles(Path.Combine(Corpus.Root, "entries")).Where(m => !m.EndsWith(".txt")).Select(m => $"entries/{Path.GetFileName(m)}").Order(StringComparer.Ordinal),
        "apps/react/index.html",
        "apps/vue/index.html",
        "apps/solid/index.html",
        "apps/solid-server/main.tsx",
        "apps/svelte/index.html",
        "apps/svelte-server/main.ts",
        "apps/vue-macros/index.html",
        "apps/decorators/main.ts",
        "pnpm/index.html",
        "svelte4/index.html",
        "angular/index.html",
    ];

    public static TheoryData<string, bool> Cases
    {
        get
        {
            var result = new TheoryData<string, bool>();

            foreach (var entry in Entries)
            {
                result.Add(entry, false);
                result.Add(entry, true);
            }

            return result;
        }
    }

    // What somebody would have in a preset.
    private static BundleOptions GetOptions(string entry) => entry switch
    {
        "entries/buffer.js" => new() { Provide = new Dictionary<string, string> { ["Buffer"] = "buffer#Buffer" } },
        "apps/solid-server/main.tsx" => new() { Platform = NetPack.Graph.Platform.Node, Hydratable = true },
        "apps/svelte-server/main.ts" => new() { Platform = NetPack.Graph.Platform.Node },
        _ => new(),
    };

    [CorpusTheory]
    [MemberData(nameof(Cases))]
    public async Task Bundles_work(string entry, bool minify)
    {
        Assert.True(Corpus.IsInstalled, "The packages are not installed, run ./corpus.sh");

        var path = Path.Combine(Corpus.Root, entry);
        var folder = Path.GetDirectoryName(path)!;
        var isScript = entry.StartsWith("entries/");
        var check = Path.Combine(folder, "check.mjs");
        var output = Directory.CreateTempSubdirectory("netpack-corpus-").FullName;

        try
        {
            await Bundler.WriteToDirectoryAsync(path, output, GetOptions(entry) with { Minify = minify });

            foreach (var file in Directory.GetFiles(output, "*.js"))
            {
                Assert.Empty(Parser.ParseModule(await File.ReadAllTextAsync(file), file, new ParserOptions { Tolerant = true, Jsx = false, TypeScript = false }).Diagnostics);
            }

            await File.WriteAllTextAsync(Path.Combine(output, "package.json"), """{"type":"module"}""");
            var main = entry.EndsWith(".html") ? Path.GetFileName(entry) : Path.ChangeExtension(Path.GetFileName(entry), ".js");
            var result = await NodeProcess.RunAsync(Path.Combine(Corpus.Root, "run.mjs"), [output, main, .. File.Exists(check) ? new[] { check } : []]);

            if (result is null)
            {
                Assert.False(Corpus.IsRequired, "Node is not installed.");
                return;
            }

            var expected = await File.ReadAllTextAsync(isScript ? Path.ChangeExtension(path, ".txt") : Path.Combine(folder, "expected.txt"));
            Assert.Equal(expected.ReplaceLineEndings("\n").Trim(), result);
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    /// <summary>Not a part of the corpus itself, i.e. also checked without it: a new package
    /// or application is not worth much if nothing uses it.</summary>
    [Fact]
    public void Everything_in_the_corpus_is_used()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(Corpus.Root, "package.json")));
        var packages = manifest.RootElement.GetProperty("dependencies").EnumerateObject().Select(m => m.Name);
        var sources = Directory.GetFiles(Path.Combine(Corpus.Root, "entries"))
            .Concat(Directory.GetFiles(Path.Combine(Corpus.Root, "apps"), "*", SearchOption.AllDirectories))
            .Select(File.ReadAllText)
            .ToList();

        // These are needed by other packages only, i.e. are peers or replace what Node has.
        string[] indirect = ["@emotion/react", "@emotion/styled", "buffer", "string_decoder"];
        Assert.All(packages.Except(indirect), m => Assert.Contains(sources, n => n.Contains($"\"{m}\"") || n.Contains($"\"{m}/")));

        var apps = Directory.GetDirectories(Path.Combine(Corpus.Root, "apps")).Select(m => Path.GetFileName(m)!);
        Assert.All(apps, m => Assert.Contains(Entries, n => n.StartsWith($"apps/{m}/")));
    }
}
