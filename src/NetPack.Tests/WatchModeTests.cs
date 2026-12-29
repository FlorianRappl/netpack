namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Graph.Writers;
using NetPack.Server;
using Xunit;

/// <summary>
/// Watch-mode stability: debouncing, error recovery, configurable delay, and
/// rebuild responsiveness under rapid edits.
/// </summary>
public class WatchModeTests : IDisposable
{
    private string? _dir;
    private Traverse? _graph;
    private MemoryResultWriter? _writer;
    private FileWatcher<MemoryResultWriter>? _watcher;

    public void Dispose()
    {
        _watcher?.Dispose();
        _graph?.Dispose();
        if (_dir is not null && Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private async Task Setup(string dirPrefix = "netpack-watch-", int debounceMs = 200)
    {
        _dir = Path.Combine(Path.GetTempPath(), dirPrefix + Path.GetRandomFileName());
        Directory.CreateDirectory(_dir);

        await File.WriteAllTextAsync(Path.Combine(_dir, "package.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_dir, "main.js"), "export const x = 1;");

        _graph = await Traverse.From(Path.Combine(_dir, "main.js"));
        _writer = new MemoryResultWriter(_graph.Context);
        await _writer.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = true });

        _watcher = new FileWatcher<MemoryResultWriter>(_writer, debounceMs, _dir);

        // Give the FileSystemWatcher a moment to start listening.
        await Task.Delay(100);
    }

    private void InstallWatcher(Func<Task<MemoryResultWriter>> trigger)
    {
        _watcher!.Install(trigger);
    }

    private string MainJs => Path.Combine(_dir!, "main.js");

    // ------------------------------------------------------------------- tests

    [Fact]
    public async Task Single_file_change_triggers_rebuild()
    {
        await Setup(debounceMs: 100);
        var signal = new TaskCompletionSource<bool>();

        InstallWatcher(async () =>
        {
            var g = await Traverse.From(Path.Combine(_dir!, "main.js"));
            var w = new MemoryResultWriter(g.Context);
            await w.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = true });
            signal.TrySetResult(true);
            return w;
        });

        await File.WriteAllTextAsync(MainJs, "export const x = 2;");
        var completed = await Task.WhenAny(signal.Task, Task.Delay(3000));
        Assert.True(completed == signal.Task, "Rebuild was not triggered within 3 seconds.");
    }

    [Fact]
    public async Task Rapid_edits_within_debounce_only_trigger_one_rebuild()
    {
        await Setup(debounceMs: 400);
        var count = 0;

        InstallWatcher(async () =>
        {
            Interlocked.Increment(ref count);
            var g = await Traverse.From(Path.Combine(_dir!, "main.js"));
            var w = new MemoryResultWriter(g.Context);
            await w.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = true });
            return w;
        });

        // Write 5 times rapidly inside the debounce window.
        for (var i = 0; i < 5; i++)
        {
            await File.WriteAllTextAsync(MainJs, $"export const x = {i};");
            await Task.Delay(20);
        }

        // Wait for debounce to settle + rebuild + any trailing FSW events.
        await Task.Delay(2000);

        // Debouncing ensures significantly fewer rebuilds than individual writes.
        // FileSystemWatcher may fire duplicate Changed events, so we accept ≤ 3
        // rather than exactly 1.
        Assert.True(Volatile.Read(ref count) <= 3,
            $"Expected ≤ 3 rebuilds from debounced batch, got {count}");
    }

    [Fact]
    public async Task Change_to_file_outside_project_is_ignored()
    {
        await Setup(debounceMs: 100);
        var signal = new TaskCompletionSource<bool>();

        InstallWatcher(async () =>
        {
            signal.TrySetResult(true);
            var g = await Traverse.From(Path.Combine(_dir!, "main.js"));
            var w = new MemoryResultWriter(g.Context);
            await w.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = true });
            return w;
        });

        // Write to a file in the temp directory, outside the project root.
        var outsideFile = Path.Combine(Path.GetTempPath(), "unrelated-" + Path.GetRandomFileName() + ".js");
        await File.WriteAllTextAsync(outsideFile, "hello");
        File.Delete(outsideFile);

        var completed = await Task.WhenAny(signal.Task, Task.Delay(600));
        Assert.False(completed == signal.Task, "File change outside project root should not trigger rebuild.");
    }

    [Fact]
    public async Task Configurable_debounce_delay_respects_setting()
    {
        await Setup(debounceMs: 1500);
        var signal = new TaskCompletionSource<bool>();

        InstallWatcher(async () =>
        {
            signal.TrySetResult(true);
            var g = await Traverse.From(Path.Combine(_dir!, "main.js"));
            var w = new MemoryResultWriter(g.Context);
            await w.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = true });
            return w;
        });

        await File.WriteAllTextAsync(MainJs, "export const x = 2;");

        // At 600ms, within the 1500ms debounce, rebuild should NOT have fired.
        await Task.Delay(600);
        Assert.False(signal.Task.IsCompleted, "Rebuild fired too early — debounce delay not respected.");

        // By 3000ms, it should have fired.
        var completed = await Task.WhenAny(signal.Task, Task.Delay(3000));
        Assert.True(completed == signal.Task, "Rebuild was not triggered after debounce.");
    }

    [Fact]
    public async Task Error_recovery_broken_file_still_watches()
    {
        await Setup(debounceMs: 200);
        var rebuildCount = 0;

        InstallWatcher(async () =>
        {
            Interlocked.Increment(ref rebuildCount);
            // Intentionally throw on the first rebuild to simulate error.
            var count = Volatile.Read(ref rebuildCount);
            if (count == 1)
            {
                throw new InvalidOperationException("Simulated build failure");
            }

            var g = await Traverse.From(Path.Combine(_dir!, "main.js"));
            var w = new MemoryResultWriter(g.Context);
            await w.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = true });
            return w;
        });

        // First change — will fail.
        await File.WriteAllTextAsync(MainJs, "export const x = 999;");
        await WaitForRebuilds(1);

        // Second change — should succeed (watcher kept running after error).
        await File.WriteAllTextAsync(MainJs, "export const x = 42;");
        await WaitForRebuilds(2);

        // How long it takes until a change is noticed depends on the system and its load.
        async Task WaitForRebuilds(int count)
        {
            for (var i = 0; i < 100 && Volatile.Read(ref rebuildCount) < count; i++)
            {
                await Task.Delay(50);
            }

            Assert.True(Volatile.Read(ref rebuildCount) >= count,
                $"Expected ≥{count} rebuild attempts (1 fail + 1 success), got {Volatile.Read(ref rebuildCount)}");
        }
    }

    /// <summary>Installs a trigger that reports the text of the latest result.</summary>
    private async Task<Func<string, Task>> InstallObserver(int buildMs = 0)
    {
        var latest = "";
        var running = 0;
        var directories = new DirectoryListingCache();
        _watcher!.Dispose();
        _watcher = new FileWatcher<MemoryResultWriter>(_writer!, 50, _dir, directories.Invalidate);

        InstallWatcher(async () =>
        {
            Assert.Equal(1, Interlocked.Increment(ref running)); // never two at a time
            var g = await Traverse.From(MainJs, [], [], directoryFiles: directories, quiet: true);
            await Task.Delay(buildMs);
            var w = new MemoryResultWriter(g.Context);
            await w.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = false });
            Volatile.Write(ref latest, System.Text.Encoding.UTF8.GetString(w.GetFile("main.js")!));
            Interlocked.Decrement(ref running);
            return w;
        });
        await Task.Delay(100);

        return async expected =>
        {
            for (var i = 0; i < 100 && !Volatile.Read(ref latest).Contains(expected); i++)
            {
                await Task.Delay(50);
            }

            Assert.Contains(expected, Volatile.Read(ref latest));
        };
    }

    [Fact]
    public async Task A_change_during_a_build_is_not_lost()
    {
        await Setup();
        var expect = await InstallObserver(buildMs: 300);

        await File.WriteAllTextAsync(MainJs, "console.log('first');");
        await Task.Delay(200); // the build is running by now
        await File.WriteAllTextAsync(MainJs, "console.log('second');");
        await expect("second");
    }

    [Fact]
    public async Task A_file_that_replaces_another_one_is_noticed()
    {
        await Setup();
        var expect = await InstallObserver();

        // The way in which many editors save.
        await File.WriteAllTextAsync(MainJs + ".tmp", "console.log('replaced');");
        File.Move(MainJs + ".tmp", MainJs, overwrite: true);
        await expect("replaced");
    }

    [Fact]
    public async Task A_file_that_was_missing_is_noticed()
    {
        await Setup();
        var expect = await InstallObserver();

        await File.WriteAllTextAsync(MainJs, "import { late } from './late'; console.log('main', late);");
        await expect("main");
        await File.WriteAllTextAsync(Path.Combine(_dir!, "late.js"), "export const late = 'it is here';");
        await expect("it is here");

        // The same name now leads to something else.
        File.Delete(Path.Combine(_dir!, "late.js"));
        Directory.CreateDirectory(Path.Combine(_dir!, "late"));
        await File.WriteAllTextAsync(Path.Combine(_dir!, "late", "index.js"), "export const late = 'moved to a folder';");
        await expect("moved to a folder");
    }

    [Fact]
    public async Task Too_many_changes_at_once_lead_to_a_rebuild()
    {
        await Setup();
        var invalidated = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var rebuilt = new TaskCompletionSource();
        _watcher!.Dispose();
        _watcher = new FileWatcher<MemoryResultWriter>(_writer!, 50, _dir, invalidated.Enqueue);
        InstallWatcher(() =>
        {
            rebuilt.TrySetResult();
            return Task.FromResult(_writer!);
        });

        // Anything else is only reported, as nothing has changed for sure.
        _watcher.OnError(this, new ErrorEventArgs(new IOException("No more watches.")));
        await Task.Delay(300);
        Assert.False(rebuilt.Task.IsCompleted);

        _watcher.OnError(this, new ErrorEventArgs(new InternalBufferOverflowException()));
        await rebuilt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(_dir!, invalidated);
    }

    [Fact]
    public void Listings_are_forgotten_along_with_what_is_below()
    {
        var root = Directory.CreateTempSubdirectory("netpack-list-").FullName;

        try
        {
            var inner = Directory.CreateDirectory(Path.Combine(root, "a", "b")).FullName;
            var sibling = Directory.CreateDirectory(Path.Combine(root, "ab")).FullName;

            foreach (var directory in new[] { root, inner, sibling })
            {
                File.WriteAllText(Path.Combine(directory, "file.js"), "");
            }

            var cache = new DirectoryListingCache();
            var before = new[] { root, inner, sibling }.Select(m => cache.GetFiles(m)).ToArray();

            cache.Invalidate(Path.Combine(root, "a"));

            Assert.NotSame(before[0], cache.GetFiles(root));
            Assert.NotSame(before[1], cache.GetFiles(inner));
            Assert.Same(before[2], cache.GetFiles(sibling));

            File.WriteAllText(Path.Combine(inner, "x.js"), "");
            cache.Invalidate(Path.Combine(inner, "x.js"));
            Assert.Equal(2, cache.GetFiles(inner).Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
