namespace NetPack.Graph;

using System.Collections.Concurrent;

/// <summary>
/// Caches directory listings so extensionless resolution does not re-scan the
/// same folder repeatedly during a build. Every build has one; watch mode keeps a
/// single instance alive across rebuilds and invalidates affected directories
/// before the next one.
/// </summary>
public sealed class DirectoryListingCache
{
    private readonly ConcurrentDictionary<string, Listing> _files = new(System.StringComparer.Ordinal);

    /// <summary>
    /// One directory's files. The lookup set is what resolution probes: a listing is
    /// asked about once per candidate extension and importer, so scanning the array
    /// each time is quadratic for the large flat folders found in icon/util packages.
    /// </summary>
    private sealed class Listing(string[] files)
    {
        public readonly string[] Files = files;
        public readonly HashSet<string> Lookup = new(files, System.StringComparer.Ordinal);
    }

    public string[] GetFiles(string directory)
        => _files.GetOrAdd(directory, static dir => new Listing(Directory.GetFiles(dir))).Files;

    /// <summary>
    /// Returns the set of files in <paramref name="directory"/> for membership tests.
    /// <paramref name="cached"/> tells whether it was served from an earlier listing,
    /// i.e. whether a miss may be due to a file that was created since then.
    /// </summary>
    internal IReadOnlySet<string> GetLookup(string directory, out bool cached)
    {
        if (_files.TryGetValue(directory, out var listing))
        {
            cached = true;
            return listing.Lookup;
        }

        cached = false;
        return Refresh(directory);
    }

    /// <summary>Lists <paramref name="directory"/> anew, replacing any cached listing.</summary>
    internal IReadOnlySet<string> Refresh(string directory)
    {
        var listing = new Listing(Directory.GetFiles(directory));
        _files[directory] = listing;
        return listing.Lookup;
    }

    public void Invalidate(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var directory = Directory.Exists(path)
            ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path))
            : Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
        {
            _files.TryRemove(directory, out _);
        }
    }

    public void Clear() => _files.Clear();
}
