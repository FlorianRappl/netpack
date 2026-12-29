namespace NetPack;

using System;
using System.IO;

static class OutputDirectory
{
    /// <summary>
    /// Deletes what earlier builds left in <paramref name="directory"/>. That must not
    /// be a directory the sources are in: <c>--outdir . --clean</c> would delete the
    /// project instead of the output.
    /// </summary>
    public static void Clean(string directory, IEnumerable<string> entries, string workingDirectory)
    {
        if (entries.Any(m => Contains(directory, m)) || Contains(directory, workingDirectory))
        {
            throw new InvalidOperationException($"Cannot --clean '{directory}', as it contains the sources. Choose another --outdir or --outfile.");
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, true);
        }
    }

    private static bool Contains(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
}
