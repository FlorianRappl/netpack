namespace NetPack.Graph.Writers;

/// <summary>
/// Precomputed source paths for watch-mode lookups. It turns repeated file and
/// directory membership checks into constant-time set lookups.
/// </summary>
internal sealed class SourcePathIndex
{
    private readonly HashSet<string> _files;
    private readonly HashSet<string> _directories;

    public SourcePathIndex(BundlerContext context)
    {
        _files = new HashSet<string>(StringComparer.Ordinal);
        _directories = new HashSet<string>(context.WatchedDirectories.Keys, StringComparer.Ordinal);

        foreach (var fileName in context.Modules.Values.Select(m => m.FileName).Concat(context.WatchedFiles.Keys))
        {
            _files.Add(fileName);

            var directory = Path.GetDirectoryName(fileName);
            if (!string.IsNullOrEmpty(directory))
            {
                _directories.Add(directory);
            }
        }
    }

    public IEnumerable<string> Directories => _directories;

    public bool ContainsFile(string fullPath) => _files.Contains(fullPath);

    public bool ContainsDirectory(string fullPath) => _directories.Contains(fullPath);
}