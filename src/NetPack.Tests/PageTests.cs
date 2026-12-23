namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NetPack;
using NetPack.Config;
using Xunit;

/// <summary>Pages with several scripts. Whatever they have in common exists once, no
/// matter which bundles it ended up in.</summary>
public class PageTests
{
    private static readonly (string, string)[] Files =
    [
        ("index.html", """<!doctype html><html><head><title>x</title></head><body><script src="./one.js"></script><script src="./two.js"></script></body></html>"""),
        ("one.js", "import { next } from './state.js'; import { late } from './late.js'; console.log('one', next(), late); import('./lazy.js').then(m => console.log('lazy', m.default(), m.same(next)));"),
        ("two.js", "import { next } from './state.js'; console.log('two', next());"),
        ("lazy.js", "import { next } from './state.js'; import { late } from './late.js'; export default () => next(); export const same = other => other === next && late === 'late';"),
        ("state.js", "console.log('state'); let count = 0; export const next = () => ++count;"),
        ("late.js", "console.log('late'); export const late = 'late';"),
    ];

    public static TheoryData<bool, string?, int> Variants() => new()
    {
        { false, null, 0 },
        { true, null, 0 },
        { false, "all", 0 },
        { true, "all", 0 },
        { false, "all", 1_000_000 }, // too small for a chunk, i.e. all scripts have a copy
        { true, "all", 1_000_000 },
    };

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task Modules_run_once_and_share_their_state(bool minify, string? chunks, int minSize)
    {
        using var project = new TestProject(Files);
        var files = await project.Bundle("index.html", new BundleOptions
        {
            Minify = minify,
            SplitChunks = chunks is null ? null : new SplitChunksConfig { Chunks = chunks, MinSize = minSize },
        });
        var scripts = Regex.Matches(files["index.html"], @"<script[^>]*src=""(\./[^""]+)""").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(2, scripts.Count);

        if (await project.Run(string.Concat(scripts.Select(m => $"await import('{m}');\n"))) is { } printed)
        {
            var lines = printed.Split('\n');
            Assert.Single(lines, "state");
            Assert.Single(lines, "late");
            Assert.Contains("one 1 late", lines);
            // The chunk may arrive before or after the second script.
            Assert.True(lines.Contains("two 2") ? lines.Contains("lazy 3 true") : lines.Contains("two 3") && lines.Contains("lazy 2 true"), printed);
        }
    }

    [Fact]
    public async Task Two_builds_on_one_page_do_not_interfere()
    {
        var outputs = new List<string>();

        foreach (var name in new[] { "a", "b" })
        {
            using var project = new TestProject(
                ("main.js", "import { v } from './v.js'; globalThis.seen = [...(globalThis.seen ?? []), v];"),
                ("v.js", $"export const v = '{name}';"));
            outputs.Add((await project.Bundle("main.js"))["main.js"]);
        }

        using var page = new TestProject();
        await page.Bundle("package.json"); // merely for an output folder
        await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(page.Output, "a.js"), outputs[0]);
        await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(page.Output, "b.js"), outputs[1]);

        if (await page.Run("await import('./a.js'); await import('./b.js'); console.log(globalThis.seen.join());") is { } printed)
        {
            Assert.Equal("a,b", printed);
        }
    }
}
