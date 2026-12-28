namespace NetPack.Plugins;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using NetPack.Graph;

/// <summary>
/// The hooks about a whole run (<c>failed</c>, <c>invalid</c>, <c>watchClose</c> and
/// <c>shutdown</c>). They belong to the command instead of a build, since there may be
/// many builds, or not even one that got far enough to have hooks of its own.
///
/// What goes wrong in one of them is reported, but has no influence on the run.
/// </summary>
internal sealed class RunHooks(
    IReadOnlyDictionary<string, IReadOnlyList<HookBinding>> modules,
    string root,
    bool isDevelopment = false,
    bool isWatching = false,
    Func<IHookRunner>? createRunner = null) : IAsyncDisposable
{
    private readonly Func<IHookRunner> _createRunner = createRunner ?? (() => new NodeHookRunner(new NodeJs(root)));
    private IHookRunner? _runner;
    private bool _isDisposed;

    /// <summary>Creates the hooks for what is built from the given entry point.</summary>
    public static RunHooks For(string file, IReadOnlyDictionary<string, IReadOnlyList<HookBinding>> modules, bool isDevelopment = false, bool isWatching = false)
        => new(modules, Traverse.GetRoot(file), isDevelopment, isWatching);

    /// <summary>Something has changed, i.e. the next build is about to start.</summary>
    public Task Invalidate() => Fire("invalid", static (hooks, context) => Call(hooks.Invalid, context));

    /// <summary>A build did not lead to a result.</summary>
    public Task Fail(Exception error) => Fire("failed", static (hooks, context) => Call(hooks.Failed, context), error);

    /// <summary>Runs a build, where an exception means that it has failed.</summary>
    public async Task<T> Track<T>(Func<Task<T>> build)
    {
        try
        {
            return await build();
        }
        catch (Exception ex)
        {
            await Fail(ex);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;

        // Ctrl+C reaches all processes of the terminal. So the one that ran the hooks so far
        // may be gone already.
        Release();

        if (isWatching)
        {
            await Fire("watchClose", static (hooks, context) => Call(hooks.WatchClose, context));
        }

        await Fire("shutdown", static (hooks, context) => hooks.Shutdown.CallAsync(context));
        Release();
    }

    private static Task Call(SyncHook<CompilerContext> hook, CompilerContext context)
    {
        hook.Call(context);
        return Task.CompletedTask;
    }

    private async Task Fire(string name, Func<CompilerHooks, CompilerContext, Task> call, Exception? error = null)
    {
        if (!modules.TryGetValue(name, out var bindings))
        {
            return;
        }

        try
        {
            var hooks = new BuildHooks();
            _runner ??= _createRunner();
            PresetHooks.Bind(hooks, new Dictionary<string, IReadOnlyList<HookBinding>> { [name] = bindings }, _runner, root);
            await call(hooks.Compiler, new CompilerContext { IsDevelopment = isDevelopment, Error = error });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[netpack] The hook '{name}' failed: {ex.Message}");
        }
    }

    private void Release()
    {
        (_runner as IDisposable)?.Dispose();
        _runner = null;
    }
}
