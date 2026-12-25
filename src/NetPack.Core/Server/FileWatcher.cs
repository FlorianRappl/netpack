namespace NetPack.Server;

class FileWatcher<T> : IDisposable
    where T : IFileLocator
{
    private readonly FileSystemWatcher _watcher;
    private readonly string _root;
    // Folder of a linked package outside of the root -> its watcher.
    private readonly Dictionary<string, FileSystemWatcher> _linked = new(StringComparer.Ordinal);
    private FileSystemEventHandler? _onChange;
    private RenamedEventHandler? _onRename;
    private Func<Task<T>>? _trigger;
    private readonly HashSet<string> _errors = [];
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
        _root = root ?? Environment.CurrentDirectory;
        _watcher = Watch(_root);
    }

    private FileSystemWatcher Watch(string directory)
    {
        var watcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = true,
            // Only matters on Windows, where the default is soon exceeded by, e.g., a checkout.
            InternalBufferSize = 64 * 1024,
        };

        // Already needed when it starts, as this is when the system may run out of watches.
        watcher.Error += OnError;
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    /// <summary>
    /// Handles what would otherwise look like nothing has changed. If there were too many
    /// changes at once nobody knows which ones, so everything is considered to be affected.
    /// </summary>
    internal void OnError(object sender, ErrorEventArgs e)
    {
        var error = e.GetException();

        if (error is InternalBufferOverflowException)
        {
            string[] directories;

            lock (_lock)
            {
                directories = [_root, .. _linked.Keys];
            }

            foreach (var directory in directories)
            {
                _invalidateDirectory?.Invoke(directory);
            }

            if (_trigger is { } trigger)
            {
                Schedule(trigger);
            }

            return;
        }

        lock (_lock)
        {
            // Comes once per directory if there are not enough watches.
            if (_disposed || !_errors.Add(error.Message))
            {
                return;
            }
        }

        Console.Error.WriteLine($"[netpack] Some changes may go unnoticed, as watching the files failed: {error.Message}");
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

        _trigger = trigger;
        _onChange = OnChange;
        _onRename = OnChange;
        Attach(_watcher);
        WatchLinkedPackages();
    }

    private void Attach(FileSystemWatcher watcher)
    {
        watcher.Changed += _onChange;
        watcher.Created += _onChange;
        watcher.Deleted += _onChange;
        watcher.Renamed += _onRename;
    }

    /// <summary>
    /// The packages of a workspace are next to the one that is built, i.e. outside of what is
    /// watched. There is one watcher per package, as the system only provides a few. What
    /// was installed does not change while somebody works on the project.
    /// </summary>
    private void WatchLinkedPackages()
    {
        foreach (var directory in _source.Directories)
        {
            if (IsWithin(_root, directory) || directory.Split('/', '\\').Contains("node_modules") || FindPackage(directory) is not { } package)
            {
                continue;
            }

            lock (_lock)
            {
                if (!_disposed && !_linked.Keys.Any(m => IsWithin(m, package)) && !IsWithin(package, _root))
                {
                    var watcher = Watch(package);
                    Attach(watcher);
                    _linked.Add(package, watcher);
                }
            }
        }
    }

    private static string? FindPackage(string? directory)
    {
        while (directory is not null && !File.Exists(Path.Combine(directory, "package.json")))
        {
            directory = Path.GetDirectoryName(directory);
        }

        return directory;
    }

    private static bool IsWithin(string directory, string path)
        => path.StartsWith(directory, StringComparison.Ordinal)
            && (path.Length == directory.Length || Path.EndsInDirectorySeparator(directory) || path[directory.Length] == Path.DirectorySeparatorChar);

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
            WatchLinkedPackages();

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

        foreach (var watcher in _linked.Values)
        {
            watcher.Dispose();
        }

        inFlight.Wait(TimeSpan.FromSeconds(5));
    }
}
