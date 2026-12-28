namespace NetPack.Graph.Writers;

using System.Linq;
using NetPack.Server;

sealed class DiskResultWriter(BundlerContext context, string target) : ResultWriter(context), IFileLocator
{
    private readonly string _target = target;
    private readonly SourcePathIndex _watchIndex = new(context);

    public bool HasFailed { get; } = context.HasErrors;

    protected override Stream OpenWrite(string name)
    {
        var fileName = Path.Combine(_target, name);

        if (name.Contains('/'))
        {
            // Only the files of `public/` keep their directories.
            Directory.CreateDirectory(Path.GetDirectoryName(fileName)!);
        }

        // File.Create truncates an existing file to zero length first. File.OpenWrite
        // (FileMode.OpenOrCreate) would leave any trailing bytes from a previous,
        // longer build in place — corrupting a bundle whenever a rebuild produces a
        // shorter file (e.g. after minification or tree-shaking removes code).
        return File.Create(fileName);
    }

    protected override byte[]? ReadEmitted(string name)
    {
        var fileName = Path.Combine(_target, name);
        return File.Exists(fileName) ? File.ReadAllBytes(fileName) : null;
    }

    protected override void WriteEmitted(string name, byte[] bytes)
        => File.WriteAllBytes(Path.Combine(_target, name), bytes);

    /// <summary>True when <paramref name="fullPath"/> is a source file that took
    /// part in this build — used by watch mode to decide whether a filesystem
    /// change warrants a rebuild.</summary>
    public bool HasFile(string fullPath) => _watchIndex.ContainsFile(fullPath);

    public IEnumerable<string> Directories => _watchIndex.Directories;

    public bool HasDirectory(string fullPath)
        => _watchIndex.ContainsDirectory(fullPath);
}
