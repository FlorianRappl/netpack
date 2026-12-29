namespace NetPack.Graph;

using System;
using System.Linq;
using NetPack.Graph.Bundles;

/// <summary>
/// Gives the bundle of the entry point the name that somebody asked for (<c>--outfile</c>),
/// instead of the one of its source file.
/// </summary>
internal static class EntryFile
{
    /// <summary>Splits the path of the output file into its directory and its name.</summary>
    public static (string Directory, string Name) Split(string path)
    {
        var name = Path.GetFileName(path);

        if (name.Length == 0 || name is "." or ".." || Directory.Exists(path))
        {
            throw new InvalidOperationException($"The output file '{path}' is a directory. Add the name of a file, or use it as the output directory.");
        }

        return (Path.GetDirectoryName(path)!, name);
    }

    /// <summary>
    /// Assigns the name before anything is written. Everything that refers to the bundle
    /// looks its name up when it is rendered.
    /// </summary>
    public static void Assign(BundlerContext context, string name)
    {
        // A page needs its name to be found, and the files next to it as well.
        if (context.Bundles.Values.Where(m => m.IsPrimary).ToArray() is not [var entry] || entry is not (JsBundle or CssBundle))
        {
            throw new InvalidOperationException("An output file is only possible for a script or a stylesheet as the entry point. Use an output directory for everything else.");
        }

        entry.FixedName = name;
        var names = context.Bundles.Values.Select(m => m.GetFileName()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var bundle in context.Bundles.Values)
        {
            if (bundle != entry && string.Equals(bundle.GetFileName(), name, StringComparison.OrdinalIgnoreCase))
            {
                var baseName = bundle.BaseName;
                var number = 2;

                while (!names.Add($"{baseName}-{number}{bundle.Type}"))
                {
                    number++;
                }

                bundle.UniqueName = $"{baseName}-{number}";
            }
        }
    }
}
