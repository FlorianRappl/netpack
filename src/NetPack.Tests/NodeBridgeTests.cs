namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using NetPack.Graph.Writers;
using Xunit;

/// <summary>
/// The connection to Node: a build must neither wait forever for a process that is not
/// there, nor lose track of the files that were only seen by one of the compilers.
/// </summary>
public class NodeBridgeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    // As the real ones are not installed: they only do what matters here.
    private const string Sass = """
        const { readFileSync } = require('fs');
        exports.compileString = (content, { url }) => {
          const partial = new URL('./_vars.scss', url);
          const vars = readFileSync(partial, 'utf8');
          if (vars.includes('mistake')) throw Object.assign(new Error('wrong'), { span: { url: partial } });
          return { css: content.replace('VARS', vars), loadedUrls: [url, partial] };
        };
        """;

    private static async Task<bool> HasNode()
    {
        var script = Path.Combine(Path.GetTempPath(), $"netpack-{Path.GetRandomFileName()}.js");
        await File.WriteAllTextAsync(script, "console.log(1)");

        try
        {
            return await NodeProcess.RunAsync(script) is not null;
        }
        finally
        {
            File.Delete(script);
        }
    }

    [Fact]
    public async Task Commands_fail_without_Node()
    {
        using var bridge = new NodeJs(Path.GetTempPath()) { Executable = "netpack-there-is-no-such-program" };

        // Those that were waiting as well as one that comes later.
        var commands = Enumerable.Range(0, 3).Select(_ => bridge.RunCommand("sass", "", "a.scss")).ToArray();

        foreach (var command in commands.Append(bridge.RunCommand("sass", "", "b.scss")))
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => command.WaitAsync(Limit));
            Assert.Contains("could not be started", error.Message);
        }
    }

    [Fact]
    public async Task Commands_fail_if_the_process_ends_right_away()
    {
        // Does not know what to do with the arguments.
        using var bridge = new NodeJs(Path.GetTempPath()) { Executable = "dotnet" };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.RunCommand("sass", "", "a.scss").WaitAsync(Limit));
        Assert.Contains("before it was ready", error.Message);
    }

    [Fact]
    public async Task Commands_fail_if_the_process_ends_while_running_them()
    {
        if (!await HasNode())
        {
            return;
        }

        using var project = new TestProject(("exit.codegen", "module.exports = () => process.exit(3);"));
        using var bridge = new NodeJs(project.Source);
        var first = bridge.RunCommand("codegen", project.PathOf("exit.codegen"));
        var second = bridge.RunCommand("codegen", project.PathOf("exit.codegen"));

        foreach (var command in new[] { first, second })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => command.WaitAsync(Limit));
            Assert.Contains("codegen", error.Message);
        }
    }

    [Fact]
    public async Task Commands_do_not_wait_once_the_bridge_is_disposed()
    {
        var bridge = new NodeJs(Path.GetTempPath());
        var command = bridge.RunCommand("unknown");
        bridge.Dispose();
        // It may have been answered already, but in any case it is over.
        await Task.WhenAny(command).WaitAsync(Limit);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => bridge.RunCommand("unknown").WaitAsync(Limit));
    }

    private static TestProject CreateSassProject(string vars)
    {
        var project = new TestProject(
            ("node_modules/sass/index.js", Sass),
            ("style.scss", "body { VARS }"),
            ("_vars.scss", vars));
        project.Edit("package.json", """{ "devDependencies": { "sass": "*" } }""");
        return project;
    }

    [Fact]
    public async Task The_partials_of_a_stylesheet_are_watched()
    {
        if (!await HasNode())
        {
            return;
        }

        using var project = CreateSassProject("color: red");
        using var graph = await Traverse.From(project.PathOf("style.scss"), [], [], quiet: true);
        var writer = new MemoryResultWriter(graph.Context);
        await writer.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = false });

        Assert.False(writer.HasFailed);
        Assert.Contains("color", Encoding.UTF8.GetString(writer.GetFile("style.css")!));
        Assert.True(((NetPack.Server.IFileLocator)writer).HasFile(project.PathOf("_vars.scss")));
        Assert.DoesNotContain(graph.Context.Modules.Values, m => m.FileName.EndsWith("_vars.scss"));
    }

    [Fact]
    public async Task A_partial_with_a_mistake_is_watched()
    {
        if (!await HasNode())
        {
            return;
        }

        using var project = CreateSassProject("mistake");
        using var graph = await Traverse.From(project.PathOf("style.scss"), [], [], quiet: true);
        var writer = new MemoryResultWriter(graph.Context);

        Assert.True(writer.HasFailed);
        Assert.True(((NetPack.Server.IFileLocator)writer).HasFile(project.PathOf("_vars.scss")));
    }
}
