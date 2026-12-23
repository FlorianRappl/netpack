namespace NetPack.Graph;

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using static NetPack.Helpers;

public sealed class Dependency(string location, JsonElement meta, bool useBrowserField = true)
{
    private readonly JsonElement sideEffects = meta.TryGetProperty("sideEffects", out var element) ? element : default;

    public string Location => location;

    // A package.json within a package often consists of nothing but an entry point.
    public string Name => GetString("name") ?? Path.GetFileName(Path.GetDirectoryName(location))!;

    public string Version => GetString("version") ?? "";

    private string? GetString(string name)
        => meta.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    /// <summary>The stylesheet of the package, from the package.json <c>style</c> field.</summary>
    public string? Style => GetString("style") is { } style ? CombinePath(Path.GetDirectoryName(location)!, style) : null;

    /// <summary>The declared license as an SPDX id, from the package.json
    /// <c>license</c> field (string or <c>{ "type": … }</c>) or the legacy
    /// <c>licenses</c> array. Null when not declared.</summary>
    public string? License
    {
        get
        {
            if (meta.TryGetProperty("license", out var license))
            {
                if (license.ValueKind == JsonValueKind.String)
                {
                    return license.GetString();
                }

                if (license.ValueKind == JsonValueKind.Object &&
                    license.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
                {
                    return type.GetString();
                }
            }

            if (meta.TryGetProperty("licenses", out var licenses) && licenses.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in licenses.EnumerateArray())
                {
                    if (entry.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
                    {
                        return type.GetString();
                    }
                }
            }

            return null;
        }
    }

    private readonly Lazy<string> _entry = new(() =>
    {
        var entries = GetEntries(location, meta, GetFields(useBrowserField)).ToList();
        return entries.Find(File.Exists) ?? entries[0];
    });

    public string Entry => _entry.Value;

    /// <summary>
    /// What the fields for the entry point refer to, the preferred one first. Packages do
    /// not always ship everything that is mentioned in there (<c>source</c> in particular),
    /// and leave out the extension at times.
    /// </summary>
    internal IEnumerable<string> Entries => GetEntries(location, meta, GetFields(useBrowserField));

    /// <summary>The same for those who use <c>require</c>.</summary>
    internal IEnumerable<string> CommonJsEntries => GetEntries(location, meta, useBrowserField ? ["browser", "main"] : ["main"]);

    /// <summary>True if this is the package with the given name.</summary>
    internal bool IsNamed(string name) => GetString("name") == name;

    /// <summary>
    /// True when the package declares an <c>exports</c> field. When present it is
    /// authoritative: only the subpaths it lists are importable, and the legacy
    /// <c>main</c>/<c>module</c>/<c>browser</c> fields are ignored for resolution.
    /// </summary>
    public bool HasExports => meta.TryGetProperty("exports", out var exports) &&
        exports.ValueKind is JsonValueKind.Object or JsonValueKind.String or JsonValueKind.Array;

    /// <summary>
    /// Resolves a subpath through the package's <c>exports</c> field. Pass
    /// <c>"."</c> for the package root or <c>"./sub"</c> for a subpath import.
    /// <paramref name="conditions"/> are the active condition names (see
    /// <see cref="PlatformTarget.Conditions"/>); <c>default</c> always matches.
    /// Returns an absolute file path, or null when the subpath is not exported.
    /// </summary>
    public string? ResolveExport(string subpath, IReadOnlyList<string> conditions)
    {
        if (!meta.TryGetProperty("exports", out var exports))
        {
            return null;
        }

        var target = ResolveExports(exports, subpath, conditions);

        // Targets must be package-relative ("./..."); anything else (a bare
        // specifier or a blocked null) is not a file we can resolve here.
        if (target is null || !target.StartsWith("./", StringComparison.Ordinal))
        {
            return null;
        }

        return CombinePath(Path.GetDirectoryName(location)!, target);
    }

    /// <summary>
    /// Resolves a <c>#name</c> from within the package through its <c>imports</c> field.
    /// Returns an absolute file path, the name of another package (or a module of the
    /// runtime), or null when there is no such entry.
    /// </summary>
    internal string? ResolveImport(string specifier, IReadOnlyList<string> conditions)
    {
        if (!meta.TryGetProperty("imports", out var imports) || imports.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var target = ResolveSubpathMap(imports, specifier, conditions);
        return target?.StartsWith("./", StringComparison.Ordinal) == true
            ? CombinePath(Path.GetDirectoryName(location)!, target)
            : target;
    }

    private static string? ResolveExports(JsonElement exports, string subpath, IReadOnlyList<string> conditions)
    {
        // A map whose keys start with "." lists subpaths; otherwise the value is
        // shorthand for the "." entry (a string, a fallback array, or conditions).
        if (exports.ValueKind == JsonValueKind.Object && IsSubpathMap(exports))
        {
            return ResolveSubpathMap(exports, subpath, conditions);
        }

        return subpath == "." ? ResolveTarget(exports, conditions, null) : null;
    }

    private static bool IsSubpathMap(JsonElement obj)
    {
        // Node forbids mixing "." keys with condition keys, so the first key
        // decides which kind of map this is.
        foreach (var prop in obj.EnumerateObject())
        {
            return prop.Name.StartsWith('.');
        }

        return false;
    }

    private static string? ResolveSubpathMap(JsonElement map, string subpath, IReadOnlyList<string> conditions)
    {
        // An exact subpath key wins over any pattern.
        if (map.TryGetProperty(subpath, out var exact) && !subpath.Contains('*'))
        {
            var resolved = ResolveTarget(exact, conditions, null);

            if (resolved is not null)
            {
                return resolved;
            }
        }

        // Otherwise the "*" pattern with the longest literal prefix matches.
        var bestPrefix = null as string;
        var bestSuffix = null as string;
        var bestTarget = default(JsonElement);

        foreach (var prop in map.EnumerateObject())
        {
            var key = prop.Name;
            var star = key.IndexOf('*');

            if (star < 0)
            {
                continue;
            }

            var prefix = key[..star];
            var suffix = key[(star + 1)..];

            if (subpath.Length >= prefix.Length + suffix.Length &&
                subpath.StartsWith(prefix, StringComparison.Ordinal) &&
                subpath.EndsWith(suffix, StringComparison.Ordinal) &&
                (bestPrefix is null || prefix.Length > bestPrefix.Length))
            {
                bestPrefix = prefix;
                bestSuffix = suffix;
                bestTarget = prop.Value;
            }
        }

        if (bestPrefix is not null)
        {
            var match = subpath.Substring(bestPrefix.Length, subpath.Length - bestPrefix.Length - bestSuffix!.Length);
            return ResolveTarget(bestTarget, conditions, match);
        }

        return null;
    }

    private static string? ResolveTarget(JsonElement target, IReadOnlyList<string> conditions, string? patternMatch)
    {
        switch (target.ValueKind)
        {
            case JsonValueKind.String:
                var value = target.GetString()!;
                return patternMatch is null ? value : value.Replace("*", patternMatch);

            case JsonValueKind.Object:
                // Conditions are tried in declaration order; the first that is
                // active (or "default") and resolves to a target wins.
                foreach (var prop in target.EnumerateObject())
                {
                    if (prop.Name == "default" || conditions.Contains(prop.Name))
                    {
                        var resolved = ResolveTarget(prop.Value, conditions, patternMatch);

                        if (resolved is not null)
                        {
                            return resolved;
                        }
                    }
                }

                return null;

            case JsonValueKind.Array:
                // A fallback list: the first entry that resolves wins.
                foreach (var item in target.EnumerateArray())
                {
                    var resolved = ResolveTarget(item, conditions, patternMatch);

                    if (resolved is not null)
                    {
                        return resolved;
                    }
                }

                return null;

            default:
                // null explicitly blocks a subpath.
                return null;
        }
    }

    public bool HasSideEffects(string file)
    {
        if (sideEffects.ValueKind == JsonValueKind.True)
        {
            return true;
        }
        else if (sideEffects.ValueKind == JsonValueKind.False)
        {
            return false;
        }
        else if (sideEffects.ValueKind == JsonValueKind.Array)
        {
            var path = Path.GetRelativePath(Path.GetDirectoryName(location)!, file).Replace('\\', '/');
            return _sideEffectPatterns.Value.Any(m => m.IsMatch(path));
        }
        else if (sideEffects.ValueKind == JsonValueKind.String)
        {
            return ToPattern(sideEffects.GetString()!).IsMatch(Path.GetRelativePath(Path.GetDirectoryName(location)!, file).Replace('\\', '/'));
        }

        return true;
    }

    private readonly Lazy<List<Regex>> _sideEffectPatterns = new(() => meta.GetProperty("sideEffects").EnumerateArray()
        .Where(m => m.ValueKind == JsonValueKind.String)
        .Select(m => ToPattern(m.GetString()!))
        .ToList());

    /// <summary>
    /// Translates a glob, such as <c>./src/**/*.js</c> or <c>*.{css,scss}</c>, for paths
    /// that are relative to the package. One without a directory applies everywhere.
    /// </summary>
    private static Regex ToPattern(string glob)
    {
        glob = glob.StartsWith("./", StringComparison.Ordinal) ? glob[2..] : glob.Contains('/') ? glob.TrimStart('/') : $"**/{glob}";
        var pattern = new StringBuilder("^");
        var groups = 0;

        for (var i = 0; i < glob.Length; i++)
        {
            switch (glob[i])
            {
                case '*' when i + 1 < glob.Length && glob[i + 1] == '*':
                    i++;

                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                    {
                        i++;
                        pattern.Append("(?:[^/]*/)*");
                    }
                    else
                    {
                        pattern.Append(".*");
                    }

                    break;
                case '*':
                    pattern.Append("[^/]*");
                    break;
                case '?':
                    pattern.Append("[^/]");
                    break;
                case '{':
                    groups++;
                    pattern.Append("(?:");
                    break;
                case ',' when groups > 0:
                    pattern.Append('|');
                    break;
                case '}' when groups > 0:
                    groups--;
                    pattern.Append(')');
                    break;
                default:
                    pattern.Append(Regex.Escape(glob[i].ToString()));
                    break;
            }
        }

        while (groups-- > 0)
        {
            pattern.Append(')');
        }

        return new Regex(pattern.Append('$').ToString(), RegexOptions.CultureInvariant);
    }

    /// <summary>The outcome of consulting a package's <c>browser</c> object-map for
    /// one specifier.</summary>
    public enum BrowserOverrideKind
    {
        /// <summary>The map has no entry for this specifier.</summary>
        None,

        /// <summary>Mapped to <c>false</c> — resolve to an empty module.</summary>
        Stub,

        /// <summary>Mapped to another module (<see cref="BrowserOverride.Target"/>).</summary>
        Remap,
    }

    /// <summary>A <c>browser</c>-map result: <see cref="Kind"/> plus, for a remap,
    /// the resolved <see cref="Target"/> (an absolute path when the replacement was
    /// package-relative, otherwise the bare specifier verbatim).</summary>
    public readonly record struct BrowserOverride(BrowserOverrideKind Kind, string? Target)
    {
        public static readonly BrowserOverride None = new(BrowserOverrideKind.None, null);
    }

    /// <summary>
    /// Applies this package's <c>browser</c> object-map (the web-only field that
    /// swaps Node implementations for browser ones, or stubs a module with
    /// <c>false</c>) to a bare specifier imported from within the package. Only a
    /// bare key (e.g. <c>"fs"</c>, <c>"module-name"</c>) is matched here; a
    /// package-relative replacement value (<c>"./shim.js"</c>) is returned as an
    /// absolute path. Relative <em>keys</em> (remapping one file to another) are not
    /// matched by this method — they require the resolved file path.
    /// </summary>
    public BrowserOverride ResolveBrowser(string bareSpecifier)
    {
        if (!useBrowserField
            || !meta.TryGetProperty("browser", out var browser)
            || browser.ValueKind != JsonValueKind.Object)
        {
            return BrowserOverride.None;
        }

        if (!browser.TryGetProperty(bareSpecifier, out var value))
        {
            return BrowserOverride.None;
        }

        if (value.ValueKind == JsonValueKind.False)
        {
            return new BrowserOverride(BrowserOverrideKind.Stub, null);
        }

        return ToOverride(value);
    }

    /// <summary>
    /// Applies the <c>browser</c> object-map's <em>relative</em> keys
    /// (<c>"./node.js": "./browser.js"</c>, or <c>: false</c> to stub) to an
    /// already-resolved absolute file inside this package. Matching ignores a
    /// JS/JSON extension, so a <c>"./node.js"</c> key also matches an
    /// <c>import './node'</c>. Bare keys are handled by <see cref="ResolveBrowser"/>
    /// before resolution; this covers the file-to-file swaps.
    /// </summary>
    public BrowserOverride ResolveBrowserFile(string absoluteFile)
    {
        if (!useBrowserField
            || !meta.TryGetProperty("browser", out var browser)
            || browser.ValueKind != JsonValueKind.Object)
        {
            return BrowserOverride.None;
        }

        var packageDir = Path.GetDirectoryName(location)!;

        foreach (var prop in browser.EnumerateObject())
        {
            if (!prop.Name.StartsWith('.'))
            {
                continue; // bare keys are matched pre-resolution
            }

            if (SamePathIgnoringExtension(CombinePath(packageDir, prop.Name), absoluteFile))
            {
                return ToOverride(prop.Value);
            }
        }

        return BrowserOverride.None;
    }

    private BrowserOverride ToOverride(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.False)
        {
            return new BrowserOverride(BrowserOverrideKind.Stub, null);
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var target = value.GetString()!;
            var resolved = target.StartsWith('.')
                ? CombinePath(Path.GetDirectoryName(location)!, target)
                : target;
            return new BrowserOverride(BrowserOverrideKind.Remap, resolved);
        }

        return BrowserOverride.None;
    }

    private static readonly string[] JsExtensions = [".js", ".mjs", ".cjs", ".jsx", ".ts", ".tsx", ".json"];

    private static bool SamePathIgnoringExtension(string a, string b)
        => string.Equals(a, b, StringComparison.Ordinal)
            || string.Equals(StripJsExtension(a), StripJsExtension(b), StringComparison.Ordinal);

    private static string StripJsExtension(string path)
    {
        foreach (var extension in JsExtensions)
        {
            if (path.EndsWith(extension, StringComparison.Ordinal))
            {
                return path[..^extension.Length];
            }
        }

        return path;
    }

    private static string[] GetFields(bool useBrowserField)
        => useBrowserField ? ["browser", "source", "module", "main"] : ["source", "module", "main"];

    private static IEnumerable<string> GetEntries(string location, JsonElement jsonObj, string[] fields)
    {
        var directory = Path.GetDirectoryName(location)!;

        foreach (var field in fields)
        {
            if (jsonObj.TryGetProperty(field, out var property) && property.ValueKind == JsonValueKind.String && property.GetString() is { Length: > 0 } value)
            {
                yield return CombinePath(directory, value);
            }
        }

        yield return CombinePath(directory, "index.js");
    }
}
