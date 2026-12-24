namespace NetPack.Server;

class FileWatcher<T> : IDisposable
    where T : IFileLocator
{
    private readonly FileSystemWatcher _watcher;
    private readonly Action<string>? _invalidateDirectory;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _rebuild = Task.CompletedTask;
    private bool _running;
    private int _changes;
    private bool _disposed;
    private TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private T _result;
    // The one of the latest build, even if that has failed.
    private T _source;

    private readonly int _debounceMs;

    public FileWatcher(T result, int debounceMs = 200, string? root = null, Action<string>? invalidateDirectory = null)
    {
        _result = result;
        _source = result;
        _debounceMs = debounceMs;
        _invalidateDirectory = invalidateDirectory;
        _watcher = new FileSystemWatcher(root ?? Environment.CurrentDirectory)
        {
            IncludeSubdirectories = true,
            EnableRaisingEvents = true,
        };
    }

    public T Result => _result;

    public Task Next => _tcs.Task;

    public void Install(Func<Task<T>> trigger)
    {
        void OnChange(object sender, FileSystemEventArgs e)
        {
            var isRelevant = IsRelevant(e.ChangeType, e.FullPath);

            if (e is RenamedEventArgs renamed)
            {
                // Something may have been moved away instead of being replaced.
                isRelevant |= IsRelevant(e.ChangeType, renamed.OldFullPath);
            }

            if (isRelevant)
            {
                Schedule(trigger);
            }
        }

        _watcher.Changed += OnChange;
        _watcher.Created += OnChange;
        _watcher.Deleted += OnChange;
        _watcher.Renamed += OnChange;
    }

    /// <summary>
    /// Tells whether a change may have an effect on the result. A file that appears or
    /// disappears can do so without being part of it, by making an import lead elsewhere.
    /// </summary>
    private bool IsRelevant(WatcherChangeTypes type, string path)
    {
        if (type == WatcherChangeTypes.Changed)
        {
            return _source.HasFile(path) || _result.HasFile(path);
        }

        _invalidateDirectory?.Invoke(path);

        // Might be a whole directory, for which there is no event per file.
        return IsKnown(_source) || (!ReferenceEquals(_source, _result) && IsKnown(_result));

        bool IsKnown(T files) => files.HasFile(path)
            || files.HasDirectory(path)
            || (Path.GetDirectoryName(path) is { } directory && files.HasDirectory(directory));
    }

    private void Schedule(Func<Task<T>> trigger)
    {
        lock (_lock)
        {
            // Once disposed, ignore late FileSystemWatcher events so no rebuild
            // runs against files a caller may be tearing down.
            if (_disposed)
            {
                return;
            }

            _changes++;

            // Whatever currently waits or builds is going to notice the change.
            if (!_running)
            {
                _running = true;
                _rebuild = Task.Run(() => Rebuild(trigger));
            }
        }
    }

    /// <summary>
    /// Builds until the result is up to date, each time after the changes have come to
    /// rest. There must only be one of these at a time.
    /// </summary>
    private async Task Rebuild(Func<Task<T>> trigger)
    {
        var built = 0;

        while (true)
        {
            int seen;

            lock (_lock)
            {
                if (_disposed || built == _changes)
                {
                    _running = false;
                    return;
                }

                seen = _changes;
            }

            try
            {
                await Task.Delay(_debounceMs, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                continue; // disposed
            }

            lock (_lock)
            {
                if (_disposed || seen != _changes)
                {
                    continue;
                }

                built = seen;
            }

            await Build(trigger);
        }
    }

    private async Task Build(Func<Task<T>> trigger)
    {
        try
        {
            Console.WriteLine("[netpack] File change detected — rebuilding ...");
            var result = await trigger();
            _source = result;

            if (result.HasFailed)
            {
                // The previous result remains in use until the mistake is corrected.
                Console.Error.WriteLine("[netpack] Rebuild failed: The project has errors.");
                return;
            }

            _result = result;
            Console.WriteLine("[netpack] Rebuild complete.");

            // Signal any waiters (e.g. the dev server's Next) that a new result is ready.
            var finished = _tcs;
            _tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            finished.SetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[netpack] Rebuild failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        Task inFlight;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            inFlight = _rebuild;
        }

        _stop.Cancel();

        // Stop new filesystem events first, then wait for any in-flight rebuild to
        // finish, so nothing runs a build after Dispose returns — e.g. against files
        // the caller is about to delete.
        _watcher.Dispose();
        inFlight.Wait(TimeSpan.FromSeconds(5));
    }
}
