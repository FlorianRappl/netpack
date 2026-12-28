namespace NetPack.Graph;

using System.Text.Json;
using static NetPack.Helpers;

/// <summary>What all readers of a <c>tsconfig.json</c> need: its syntax and how one leads to
/// others.</summary>
internal static class TsConfigFile
{
    public static JsonDocument Parse(string file)
    {
        using var stream = File.OpenRead(file);
        return JsonDocument.Parse(stream, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
    }

    /// <summary>
    /// The files that are named by <c>extends</c>, starting with the one that has
    /// precedence over the others, i.e. the last one.
    /// </summary>
    public static IEnumerable<string> GetParents(JsonElement root, string file)
        => GetTexts(root, "extends").Reverse().Select(m => Find(Path.GetDirectoryName(file)!, m)).OfType<string>();

    /// <summary>
    /// Some projects only have a list of others: one for the code in the browser, and one for
    /// the tools. Nothing is returned if the file is meant to be used by itself.
    /// </summary>
    public static IEnumerable<string> GetReferences(JsonElement root, string file)
    {
        if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > 0
            || !root.TryGetProperty("references", out var references) || references.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return references.EnumerateArray()
            .SelectMany(m => GetTexts(m, "path"))
            .Select(m => CombinePath(Path.GetDirectoryName(file)!, m))
            .Select(m => Directory.Exists(m) ? Path.Combine(m, "tsconfig.json") : m)
            .ToList();
    }

    private static IEnumerable<string> GetTexts(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return [];
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Array => value.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.String).Select(m => m.GetString()!).ToArray(),
            _ => [],
        };
    }

    // Either a path or something in a package, both with or without the extension.
    private static string? Find(string directory, string name)
    {
        if (name.StartsWith('.') || Path.IsPathRooted(name))
        {
            return Probe(CombinePath(directory, name));
        }

        for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
        {
            if (Probe(CombinePath(current, $"node_modules/{name}")) is { } file)
            {
                return file;
            }
        }

        return null;

        static string? Probe(string path)
            => new[] { path, $"{path}.json", Path.Combine(path, "tsconfig.json") }.FirstOrDefault(File.Exists);
    }
}
