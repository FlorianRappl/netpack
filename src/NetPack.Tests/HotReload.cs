namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Graph.Bundles;
using NetPack.Graph.Writers;
using Xunit;

/// <summary>
/// Does what <c>serve</c> does, but without a server: a page is opened, its sources change,
/// and it gets the modules that are different.
/// </summary>
internal static class HotReload
{
    /// <summary>
    /// Runs the script <paramref name="check"/> in the page (jsdom). There, <c>update()</c>
    /// applies the next one of the <paramref name="changes"/>, and prints <c>RELOAD</c> if this
    /// was not possible without loading the page again. Null if there is no Node.
    /// </summary>
    public static async Task<string?> Run(TestProject project, string page, string check, params Action[] changes)
    {
        var output = Path.Combine(project.Root, "hot");
        var moduleIds = new ModuleIdMap();
        var known = await Build(project, page, output, moduleIds);
        var updates = new List<List<string>>();

        foreach (var change in changes)
        {
            change();
            var next = await Build(project, page, Path.Combine(project.Root, $"hot{updates.Count}"), moduleIds);
            updates.Add([.. next.Where(m => known.GetValueOrDefault(m.Key) != m.Value).Select(m => $$"""{ id: {{m.Key}}, factory: (0, eval)({{JsonSerializer.Serialize("(" + m.Value + ")")}}) }""")]);
            known = next;
        }

        await File.WriteAllTextAsync(Path.Combine(output, "package.json"), """{"type":"module"}""");
        var script = Path.Combine(output, "__check.js");
        await File.WriteAllTextAsync(script, $$"""
            const updates = [{{string.Join(", ", updates.Select(m => $"() => [{string.Join(", ", m)}]"))}}];
            const pause = () => new Promise((done) => setTimeout(done, 50));
            globalThis.location = { ...location, reload: () => console.log("RELOAD") };
            const update = async () => { globalThis.__netpack.apply(updates.shift()()); await pause(); };
            const click = async (selector) => { document.querySelector(selector).click(); await pause(); };
            const print = (selector) => console.log(document.querySelector(selector).outerHTML);
            await pause();
            {{check}}
            """);
        return await NodeProcess.RunAsync(Path.Combine(Corpus.Root, "run.mjs"), output, page, script);
    }

    private static async Task<Dictionary<int, string>> Build(TestProject project, string page, string target, ModuleIdMap moduleIds)
    {
        Directory.CreateDirectory(target);
        using var graph = await Traverse.From(project.PathOf(page), [], [], moduleIds, devServer: true);
        Assert.Empty(graph.Context.Messages.Where(m => m.Severity == NetPack.Syntax.DiagnosticSeverity.Error));
        await new DiskResultWriter(graph.Context, target).WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = true });
        return new(graph.Context.ModuleFactories);
    }
}
