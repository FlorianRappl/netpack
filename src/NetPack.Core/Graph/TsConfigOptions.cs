namespace NetPack.Graph;

using System.Text.Json;
using static NetPack.Helpers;

/// <summary>
/// The <c>compilerOptions</c> of a <c>tsconfig.json</c> that have an effect on the emitted
/// code, along with those it gets by <c>extends</c>. All others are only about checking
/// types, which is not what a bundler does.
/// </summary>
internal sealed class TsConfigOptions
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] Names =
    [
        "jsx", "jsxFactory", "jsxFragmentFactory", "jsxImportSource",
        "verbatimModuleSyntax", "preserveValueImports",
        "experimentalDecorators", "emitDecoratorMetadata", "useDefineForClassFields", "target",
    ];

    public string? Jsx => _values.GetValueOrDefault("jsx");

    public string? JsxFactory => _values.GetValueOrDefault("jsxFactory");

    public string? JsxFragmentFactory => _values.GetValueOrDefault("jsxFragmentFactory");

    public string? JsxImportSource => _values.GetValueOrDefault("jsxImportSource");

    public bool KeepUnusedImports => IsEnabled("verbatimModuleSyntax") || IsEnabled("preserveValueImports");

    public bool HasLegacyDecorators => IsEnabled("experimentalDecorators");

    public bool HasDecoratorMetadata => IsEnabled("emitDecoratorMetadata");

    /// <summary>
    /// Whether a field is defined, as it is in JavaScript, or assigned like TypeScript did it
    /// before there were any. Unless it is mentioned, this depends on the version of
    /// JavaScript that is aimed at, which is an old one by default. That matters for the
    /// decorators from that time: a defined field hides whatever they do.
    /// </summary>
    public bool DefinesFields => _values.ContainsKey("useDefineForClassFields")
        ? IsEnabled("useDefineForClassFields")
        : (_values.GetValueOrDefault("target") ?? (HasLegacyDecorators ? "es5" : null))?.ToLowerInvariant() is not ("es3" or "es5" or "es6" or "es2015" or "es2016" or "es2017" or "es2018" or "es2019" or "es2020" or "es2021");

    /// <summary>
    /// Reads the file, if there is one. Whatever is wrong with it, that is no reason not to
    /// build anything.
    /// </summary>
    public static TsConfigOptions Load(string file)
    {
        var options = new TsConfigOptions();
        options.Read(file, []);
        return options;
    }

    private bool IsEnabled(string name) => _values.GetValueOrDefault(name) == "true";

    // The first value wins, i.e. what is closer to the project has to be read before.
    private void Read(string file, List<string> path)
    {
        if (path.Contains(file) || !File.Exists(file))
        {
            return;
        }

        path.Add(file);

        try
        {
            using var stream = File.OpenRead(file);
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            var root = doc.RootElement;

            if (root.TryGetProperty("compilerOptions", out var options))
            {
                ReadOptions(options);
            }

            // Of several ones the last has precedence.
            foreach (var parent in GetTexts(root, "extends").Reverse())
            {
                if (Find(Path.GetDirectoryName(file)!, parent) is { } target)
                {
                    Read(target, path);
                }
            }

            // Some projects only have a list of others here: one for the code in the browser,
            // and one for the tools. The former is what matters.
            if (path.Count == 1 && root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array && files.GetArrayLength() == 0)
            {
                ReadReferences(root, Path.GetDirectoryName(file)!);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The defaults have to do.
        }

        path.RemoveAt(path.Count - 1);
    }

    private void ReadReferences(JsonElement root, string directory)
    {
        if (!root.TryGetProperty("references", out var references) || references.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var projects = references.EnumerateArray()
            .SelectMany(m => GetTexts(m, "path"))
            .Select(m => CombinePath(directory, m))
            .Select(m => Directory.Exists(m) ? Path.Combine(m, "tsconfig.json") : m)
            .Select(Load)
            .ToList();
        var project = projects.Find(m => m.Jsx is not null) ?? projects.FirstOrDefault();

        foreach (var (name, value) in project?._values ?? [])
        {
            _values.TryAdd(name, value);
        }
    }

    private void ReadOptions(JsonElement options)
    {
        foreach (var name in Names)
        {
            if (options.TryGetProperty(name, out var value))
            {
                var text = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => null,
                };

                if (text is not null)
                {
                    _values.TryAdd(name, text);
                }
            }
        }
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
