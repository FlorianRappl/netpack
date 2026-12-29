namespace NetPack.Graph.Bundles;

public abstract class Bundle(BundlerContext context, Node root, BundleFlags flags)
{
    protected readonly BundlerContext _context = context;

    public Node Root => root;

    public bool IsPrimary => flags.HasFlag(BundleFlags.Primary);

    /// <summary>Makes it one of the entry points, which may only turn out later: another one
    /// can refer to it.</summary>
    internal void MarkAsEntry() => flags |= BundleFlags.Primary;

    public bool IsShared => flags.HasFlag(BundleFlags.Shared);

    public bool IsStandalone => flags.HasFlag(BundleFlags.Standalone);

    public string Name => root.FileName;

    public string Type => root.Type;

    /// <summary>
    /// The final output file name once a hashed naming template has been applied
    /// (see <see cref="AssignOutputName"/>). Null until assigned, in which case
    /// <see cref="GetFileName"/> derives the plain name from the entry.
    /// </summary>
    public string? OutputName { get; private set; }

    /// <summary>Set if the bundle has to be written to a certain file, no matter how the
    /// others are called (see <see cref="EntryFile"/>).</summary>
    internal string? FixedName { get; set; }

    public Node[] Items = [];

    /// <summary>The source map produced by the last <see cref="CreateStream"/>
    /// (when source maps are enabled), to be written alongside the bundle.</summary>
    public byte[]? SourceMap { get; protected set; }

    /// <summary>Set if the name of the file is already taken by another bundle, e.g. for
    /// the second one of <c>home/index.js</c> and <c>about/index.js</c>.</summary>
    internal string? UniqueName { get; set; }

    /// <summary>The output name stem (no extension) — the dependency's package
    /// name for a shared library bundle, otherwise the entry file's own name.</summary>
    public string BaseName
    {
        get
        {
            if (UniqueName is not null)
            {
                return UniqueName;
            }

            var entry = Name;
            var dependency = _context.Dependencies.FirstOrDefault(m => m.Entry == entry);
            return dependency is not null
                ? Helpers.ToFileName(dependency.Name)
                : Path.GetFileNameWithoutExtension(entry);
        }
    }

    public string GetFileName() => FixedName ?? OutputName ?? $"{BaseName}{Type}";

    /// <summary>
    /// Applies a naming template (<c>[name]</c>/<c>[hash]</c>) to fix this
    /// bundle's <see cref="OutputName"/>, e.g. <c>[name]-[hash]</c> →
    /// <c>app-1a2b3c.js</c>. Assigned before rendering so references resolve to
    /// the hashed name.
    /// </summary>
    public void AssignOutputName(string template, string hash)
    {
        var stem = template.Replace("[name]", BaseName).Replace("[hash]", hash);
        OutputName = $"{stem}{Type}";
    }

    public abstract Task<Stream> CreateStream(OutputOptions options);

    /// <summary>True when an asset should be inlined as a data URI rather than
    /// emitted as a file. Respects the global <c>--inline-limit</c> and any
    /// per-import <c>?inline=</c> override on the node.</summary>
    public static bool IsInlined(Node node, Asset asset, OutputOptions options)
    {
        if (node.InlineLimitOverride == -1) return false;
        if (node.InlineLimitOverride > 0)
            return asset.Content.Length <= node.InlineLimitOverride.Value;

        return options.InlineLimit > 0 && asset.Content.Length <= options.InlineLimit;
    }

    protected string? TryGetInlineDataUri(Node node, OutputOptions options)
    {
        if (_context.Assets.TryGetValue(node, out var asset) && IsInlined(node, asset, options))
        {
            return Helpers.ToDataUri(node.Extension, asset.Content);
        }

        return null;
    }

    protected string GetReference(Node node)
    {
        if (_context.Bundles.TryGetValue(node, out var bundle))
        {
            return bundle.GetFileName();
        }
        else if (_context.Assets.TryGetValue(node, out var asset))
        {
            return asset.GetFileName();
        }
        else
        {
            return Path.GetFileName(node.FileName);
        }
    }
}
