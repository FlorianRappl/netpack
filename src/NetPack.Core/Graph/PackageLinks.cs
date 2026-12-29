namespace NetPack.Graph;

using System.IO;

/// <summary>Finds what the links (or junctions on Windows) in a <c>node_modules</c> folder
/// lead to.</summary>
internal static class PackageLinks
{
    /// <summary>
    /// Follows all links below <paramref name="owner"/>, the folder that contains
    /// <c>node_modules</c>: that folder itself, the scope, and the package may be one. Links
    /// above it are left alone, as the project is known by the path the user has chosen.
    /// </summary>
    public static string Follow(string path, string owner)
    {
        var current = owner;

        foreach (var name in Path.GetRelativePath(owner, path).Split(Path.DirectorySeparatorChar))
        {
            current = FollowOne(Path.Combine(current, name));
        }

        return current;
    }

    private static string FollowOne(string path)
    {
        try
        {
            // On Windows a link exists even if its target does not.
            return new DirectoryInfo(path) is { Exists: true, LinkTarget: not null } link
                && link.ResolveLinkTarget(returnFinalTarget: true) is { Exists: true } target
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.FullName))
                : path;
        }
        catch (IOException)
        {
            // e.g. links that lead to each other
            return path;
        }
    }
}
