namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Plugins;
using Xunit;

/// <summary>The hooks that belong to a run instead of a single build.</summary>
public class RunHooksTests
{
    private sealed class Runner(List<string> log) : IHookRunner, IDisposable
    {
        public Task<HookInvocation?> RunAsync(string modulePath, HookInvocation payload)
        {
            log.Add($"{payload.Hook} {modulePath} {payload.Dev} {payload.Error}".Trim());
            return modulePath == "/broken.js" ? throw new InvalidOperationException("broken") : Task.FromResult<HookInvocation?>(null);
        }

        public void Dispose() => log.Add("-");
    }

    private static Dictionary<string, IReadOnlyList<HookBinding>> Bind(string module, params string[] names)
        => names.ToDictionary(m => m, m => (IReadOnlyList<HookBinding>)[new HookBinding { Module = module }]);

    private static readonly string[] All = ["failed", "invalid", "watchClose", "shutdown"];

    [Fact]
    public async Task Fires_in_the_order_of_a_run_with_watching()
    {
        var log = new List<string>();
        var hooks = new RunHooks(Bind("/a.js", All), "/root", true, true, () => new Runner(log));
        await hooks.Invalidate();
        await Assert.ThrowsAsync<IOException>(() => hooks.Track<int>(() => throw new IOException("oops")));
        Assert.Equal(5, await hooks.Track(() => Task.FromResult(5)));
        await hooks.DisposeAsync();
        await hooks.DisposeAsync();

        // The last ones have a process of their own, as Ctrl+C also ends the other one.
        Assert.Equal(["invalid /a.js True", "failed /a.js True oops", "-", "watchClose /a.js True", "shutdown /a.js True", "-"], log);
    }

    [Fact]
    public async Task Does_not_close_what_was_not_watched()
    {
        var log = new List<string>();
        await new RunHooks(Bind("/a.js", All), "/root", createRunner: () => new Runner(log)).DisposeAsync();
        Assert.Equal(["shutdown /a.js False", "-"], log);
    }

    [Fact]
    public async Task Broken_hooks_do_not_stop_the_run()
    {
        var log = new List<string>();
        var hooks = new RunHooks(Bind("/broken.js", All), "/root", false, true, () => new Runner(log));
        await hooks.Invalidate();
        await hooks.Fail(new IOException());
        await hooks.DisposeAsync();
        Assert.Equal(6, log.Count);
    }

    [Fact]
    public async Task Nothing_is_started_without_such_hooks()
    {
        var hooks = new RunHooks(Bind("/a.js", "done", "afterEmit"), "/root", true, true, () => throw new NotSupportedException());
        await hooks.Invalidate();
        await hooks.Fail(new IOException());
        await hooks.DisposeAsync();
    }

    [Theory]
    [InlineData(false, "run")]
    [InlineData(true, "watchRun")]
    public async Task Build_tells_whether_it_belongs_to_a_watch(bool isWatching, string expected)
    {
        using var project = new TestProject(
            ("main.js", "console.log(1);"),
            ("hook.cjs", "module.exports = async ({ hook, root }) => require('fs').appendFileSync(root + '/log', hook + ' ');"));
        using var graph = await Traverse.From(project.PathOf("main.js"), [], [], quiet: true, isWatching: isWatching, hookModules: Bind(project.PathOf("hook.cjs"), "run", "watchRun"));
        Assert.Equal(expected, File.ReadAllText(project.PathOf("log")).Trim());
    }

    /// <summary>Every name in the documentation has to be known, and the other way round.</summary>
    [Fact]
    public void All_hooks_are_documented()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "docs", "hooks.md")))
        {
            directory = directory.Parent;
        }

        var text = File.ReadAllText(Path.Combine(directory!.FullName, "docs", "hooks.md"));
        var names = typeof(CompilerHooks).GetProperties().Concat(typeof(CompilationHooks).GetProperties()).Select(m => char.ToLowerInvariant(m.Name[0]) + m.Name[1..]);
        Assert.All(names, name => Assert.Matches(new Regex($"`{name}`"), text));
        Assert.DoesNotContain("reserved", text);
    }
}
