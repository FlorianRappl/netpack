namespace NetPack.Graph;

using System.Text.Json;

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
    public bool DefinesFields => HasDefinedFields(HasLegacyDecorators);

    /// <summary>The same for a file that has the decorators of TypeScript, whether the option
    /// is there or not.</summary>
    public bool HasDefinedFields(bool hasLegacyDecorators) => _values.ContainsKey("useDefineForClassFields")
        ? IsEnabled("useDefineForClassFields")
        : (_values.GetValueOrDefault("target") ?? (hasLegacyDecorators ? "es5" : null))?.ToLowerInvariant() is not ("es3" or "es5" or "es6" or "es2015" or "es2016" or "es2017" or "es2018" or "es2019" or "es2020" or "es2021");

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
            using var doc = TsConfigFile.Parse(file);
            var root = doc.RootElement;

            if (root.TryGetProperty("compilerOptions", out var options))
            {
                ReadOptions(options);
            }

            foreach (var parent in TsConfigFile.GetParents(root, file))
            {
                Read(parent, path);
            }

            if (path.Count == 1)
            {
                ReadReferences(root, file);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The defaults have to do.
        }

        path.RemoveAt(path.Count - 1);
    }

    private void ReadReferences(JsonElement root, string file)
    {
        var projects = TsConfigFile.GetReferences(root, file).Select(Load).ToList();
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
}
