namespace NetPack.Server;

/// <summary>
/// Finds the file for a path of a site with several pages, the way static hosts do it:
/// <c>/about</c> is either <c>about/index.html</c> or <c>about.html</c>.
/// </summary>
static class SitePages
{
    public const string NotFound = "404.html";

    /// <summary>Finds the file without considering the page for everything that is missing.</summary>
    /// <param name="hasFile">Tells if a file, relative to the root of the site, exists.</param>
    /// <param name="path">The decoded path of the request.</param>
    public static string? Find(Func<string, bool> hasFile, string path)
    {
        var name = path.TrimStart('/');

        if (name.Length > 0 && !name.EndsWith('/') && hasFile(name))
        {
            return name;
        }

        name = name.TrimEnd('/');
        return name.Length == 0
            ? hasFile("index.html") ? "index.html" : null
            : new[] { $"{name}/index.html", $"{name}.html" }.FirstOrDefault(hasFile);
    }

    /// <summary>Removes the path under which the site is available. Null if the request is
    /// about something outside of it.</summary>
    public static string? RemoveBase(string path, string basePath)
    {
        var prefix = basePath.TrimEnd('/');

        if (prefix.Length == 0 || path == prefix)
        {
            return prefix.Length == 0 ? path : "/";
        }

        return path.StartsWith($"{prefix}/", StringComparison.Ordinal) ? path[prefix.Length..] : null;
    }
}
