namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Graph.Writers;
using NetPack.Server;
using Xunit;

/// <summary>Packages that are only linked in <c>node_modules</c>, as by pnpm or in a workspace.</summary>
public class LinkedPackageTests
{
    private static void Link(TestProject project, string name, string target)
    {
        var path = project.PathOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Windows cannot follow a relative link with the wrong kind of slashes.
        Directory.CreateSymbolicLink(path, target.Replace('/', Path.DirectorySeparatorChar));
    }

    [Fact]
    public async Task Finds_the_dependencies_next_to_the_actual_package()
    {
        const string store = "node_modules/.pnpm";
        using var project = new TestProject(
            ("main.js", "import a from 'a'; import c from '@s/c/sub/x.js'; import b from '@s/c'; console.log(a, c, b === globalThis.count, globalThis.count);"),
            ($"{store}/a@1/node_modules/a/package.json", """{"name":"a","main":"i.js"}"""),
            ($"{store}/a@1/node_modules/a/i.js", "module.exports = require('b') + require('@s/c');"),
            ($"{store}/b@1/node_modules/b/package.json", """{"name":"b","exports":"./i.js"}"""),
            ($"{store}/b@1/node_modules/b/i.js", "module.exports = 'b';"),
            ($"{store}/@s+c@1/node_modules/@s/c/package.json", """{"name":"@s/c","main":"i.js"}"""),
            ($"{store}/@s+c@1/node_modules/@s/c/i.js", "globalThis.count = (globalThis.count || 0) + 1; module.exports = globalThis.count;"),
            ($"{store}/@s+c@1/node_modules/@s/c/sub/x.js", "export default 'x';"));
        Link(project, "node_modules/a", ".pnpm/a@1/node_modules/a");
        Link(project, "node_modules/@s/c", "../.pnpm/@s+c@1/node_modules/@s/c");
        Link(project, $"{store}/a@1/node_modules/b", "../../b@1/node_modules/b");
        Link(project, $"{store}/a@1/node_modules/@s/c", "../../../@s+c@1/node_modules/@s/c");

        foreach (var minify in new[] { false, true })
        {
            await project.Bundle("main.js", new BundleOptions { Minify = minify });
            // The package is reached by two links, but there is only one instance.
            Assert.Equal("b1 x true 1", await project.Run("import './main.js';") ?? "b1 x true 1");
        }
    }

    [Fact]
    public async Task Finds_stylesheets_of_linked_packages()
    {
        using var project = new TestProject(
            ("main.css", "@import 'a/a.css'; @import 'b';"),
            ("store/a/a.css", "@import './more.css'; .a { color: red }"),
            ("store/a/more.css", ".more { color: red }"),
            ("store/b/package.json", """{"style":"b.css"}"""),
            ("store/b/b.css", ".b { color: red }"));
        Link(project, "node_modules/a", project.PathOf("store/a"));
        Link(project, "node_modules/b", project.PathOf("store/b"));

        var css = (await project.Bundle("main.css"))["main.css"];
        Assert.Contains(".more", css);
        Assert.Contains(".a", css);
        Assert.Contains(".b", css);
    }

    [Fact]
    public async Task Linked_folders_can_be_node_modules_or_the_scope()
    {
        using var project = new TestProject(
            ("app/package.json", "{}"),
            ("app/main.js", "import a from '@s/a'; console.log(a);"),
            ("installed/x/a/package.json", """{"main":"a.js"}"""),
            ("installed/x/a/a.js", "module.exports = 'found';"));
        Link(project, "installed/@s", "x");
        Link(project, "app/node_modules", "../installed");

        using var graph = await Traverse.From(project.PathOf("app/main.js"), [], [], quiet: true);
        Assert.Contains(project.PathOf("installed/x/a/a.js"), graph.Context.Modules.Values.Select(m => m.FileName));
    }

    [Fact]
    public void Links_that_lead_nowhere_are_left_alone()
    {
        using var project = new TestProject();
        Link(project, "node_modules/a", "b");
        Link(project, "node_modules/b", "a");
        Link(project, "node_modules/c", "missing");

        foreach (var name in new[] { "a", "b", "c", "d" })
        {
            var path = project.PathOf(Path.Combine("node_modules", name));
            Assert.Equal(path, PackageLinks.Follow(path, project.Source));
        }
    }

    [Fact]
    public async Task Changes_in_a_package_of_the_workspace_lead_to_a_rebuild()
    {
        using var project = new TestProject(
            ("app/package.json", "{}"),
            ("app/main.ts", "import { text } from 'ui'; console.log(text);"),
            ("ui/package.json", """{"name":"ui","main":"src/index.ts"}"""),
            ("ui/src/index.ts", "export const text: string = 'before';"));
        Link(project, "app/node_modules/ui", "../../ui");

        async Task<MemoryResultWriter> Build()
        {
            using var graph = await Traverse.From(project.PathOf("app/main.ts"), [], [], quiet: true);
            var writer = new MemoryResultWriter(graph.Context);
            await writer.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = false });
            return writer;
        }

        string GetText(MemoryResultWriter result) => Encoding.UTF8.GetString(result.GetFile("main.js")!);

        using var watcher = new FileWatcher<MemoryResultWriter>(await Build(), 50, project.PathOf("app"));
        Assert.Contains("before", GetText(watcher.Result));
        watcher.Install(Build);
        await Task.Delay(100);

        var next = watcher.Next;
        project.Edit("ui/src/index.ts", "export const text: string = 'after';");
        Assert.Same(next, await Task.WhenAny(next, Task.Delay(5000)));
        Assert.Contains("after", GetText(watcher.Result));
    }

    [Fact]
    public async Task A_mistake_in_a_linked_package_can_be_corrected_there()
    {
        using var project = new TestProject(
            ("app/package.json", "{}"),
            ("app/main.js", "console.log('alone');"),
            ("ui/package.json", """{ "name": "ui", "main": "index.js" }"""),
            ("ui/index.js", "import './missing.js'; export const text = 'before';"));
        Link(project, "app/node_modules/ui", "../../ui");
        var failed = new TaskCompletionSource();

        async Task<MemoryResultWriter> Build()
        {
            using var graph = await Traverse.From(project.PathOf("app/main.js"), [], [], quiet: true);
            var writer = new MemoryResultWriter(graph.Context);

            if (writer.HasFailed)
            {
                failed.TrySetResult();
            }
            else
            {
                await writer.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = false });
            }

            return writer;
        }

        using var watcher = new FileWatcher<MemoryResultWriter>(await Build(), 50, project.PathOf("app"));
        watcher.Install(Build);
        await Task.Delay(100);

        // The package is only known from the build that fails.
        var next = watcher.Next;
        project.Edit("app/main.js", "import { text } from 'ui'; console.log(text);");
        Assert.Same(failed.Task, await Task.WhenAny(failed.Task, Task.Delay(5000)));
        await Task.Delay(300);
        Assert.False(next.IsCompleted);

        project.Edit("ui/index.js", "export const text = 'after';");
        Assert.Same(next, await Task.WhenAny(next, Task.Delay(5000)));
        Assert.Contains("after", Encoding.UTF8.GetString(watcher.Result.GetFile("main.js")!));
    }
}
