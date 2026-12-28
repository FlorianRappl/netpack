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
    internal sealed class Listing(string[] files)
    {
        public readonly string[] Files = files;
        public readonly HashSet<string> Lookup = new(files, System.StringComparer.Ordinal);

        // Hashes only, as the names would take as much memory as the files themselves.
        private readonly HashSet<int> _stems = GetStems(files);

        /// <summary>Tells whether there might be a file that is called like this apart from
        /// its extension. If not, there is no need to try them all.</summary>
        public bool MayComplete(string path) => _stems.Contains(string.GetHashCode(path));

        private static HashSet<int> GetStems(string[] files)
        {
            var stems = new HashSet<int>(files.Length);

            foreach (var file in files)
            {
                var name = Path.GetFileName(file.AsSpan());

                // The name may contain further dots: `jquery.min` refers to `jquery.min.js`.
                if (name.LastIndexOf('.') is var dot and >= 0)
                {
                    stems.Add(string.GetHashCode(file.AsSpan(0, file.Length - name.Length + dot)));
                }
            }

            return stems;
        }
    }

    public string[] GetFiles(string directory)
        => _files.GetOrAdd(directory, static dir => new Listing(Directory.GetFiles(dir))).Files;

    /// <summary>
    /// Returns the files in <paramref name="directory"/> for membership tests, if
    /// it has been listed before. So a miss may be due to a file that was created since then.
    /// </summary>
    internal Listing? Find(string directory) => _files.GetValueOrDefault(directory);

    /// <summary>Lists <paramref name="directory"/> anew, replacing any cached listing.</summary>
    internal Listing Refresh(string directory)
    {
        var listing = new Listing(Directory.GetFiles(directory));
        _files[directory] = listing;
        return listing;
    }

    /// <summary>
    /// Forgets what a file or directory that appeared, disappeared or got renamed has an
    /// effect on: the listing it is part of as well as (for a directory) all below it.
    /// </summary>
    public void Invalidate(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        path = Path.TrimEndingDirectorySeparator(path);
        var directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
        {
            _files.TryRemove(directory, out _);
        }

        var prefix = path + Path.DirectorySeparatorChar;

        foreach (var known in _files.Keys)
        {
            if (known == path || known.StartsWith(prefix, System.StringComparison.Ordinal))
            {
                _files.TryRemove(known, out _);
            }
        }
    }

    public void Clear() => _files.Clear();
}
