namespace NetPack.Graph;

using System.Collections.Concurrent;
using NetPack.Graph.Bundles;

public class Node(string fileName, int bytes, int? variantWidth = null, int? variantHeight = null, string? variantFormat = null, int? inlineLimitOverride = null)
{
    private static int _count;

    private readonly int _number = Interlocked.Increment(ref _count);

    /// <summary>
    /// Nodes are the keys of about everything, from many threads at once. The default
    /// implementation has to keep its result in the header of the object, which is slow
    /// for the first time.
    /// </summary>
    public override int GetHashCode() => _number;

    public string FileName => fileName;

    public string ParentDir => Path.GetDirectoryName(fileName)!;

    public string Extension => Path.GetExtension(fileName)!;

    public string Type => Helpers.GetType(Extension);

    public int Bytes => bytes;

    public bool IsEmpty => bytes == 0;

    public bool IsAsset => Helpers.IsAssetType(Type);

    /// <summary>
    /// The requested pixel width for an on-the-fly image variant (an
    /// <c>&lt;img width&gt;</c> attribute, a CSS <c>background-size</c>, or a
    /// <c>?width=</c> import query param). Null for a plain reference to the
    /// original file. When only one of <see cref="VariantWidth"/> /
    /// <see cref="VariantHeight"/> is set, the other is derived by scaling
    /// from the source image's own aspect ratio at asset-processing time.
    /// </summary>
    public int? VariantWidth => variantWidth;

    /// <summary>The requested pixel height for an on-the-fly image variant. See
    /// <see cref="VariantWidth"/>.</summary>
    public int? VariantHeight => variantHeight;

    /// <summary>
    /// The requested output format for an on-the-fly image variant, from a
    /// <c>?format=</c> reference/import query param (e.g.
    /// <c>./logo.png?format=webp</c>) — lowercase, no leading dot (<c>"webp"</c>,
    /// <c>"png"</c>, <c>"jpg"</c>, <c>"jpeg"</c>, <c>"gif"</c>, <c>"bmp"</c>).
    /// Null keeps the source file's own format.
    /// </summary>
    public string? VariantFormat => variantFormat;

    /// <summary>True when this node is a resized and/or re-encoded variant of
    /// another file's content rather than a plain reference to it.</summary>
    public bool IsVariant => variantWidth is not null || variantHeight is not null || variantFormat is not null;

    /// <summary>
    /// Per-import inline override from a <c>?inline=</c> query parameter.
    /// <c>null</c> means no override (use the global threshold).
    /// <c>-1</c> (<c>?inline=never</c>) prevents inlining regardless of size.
    /// A positive value overrides the threshold in bytes for this asset
    /// (<c>?inline=100</c> → 100&#x202F;KB → 102400,
    /// <c>?inline=always</c> → <see cref="int.MaxValue"/>).
    /// </summary>
    public int? InlineLimitOverride => inlineLimitOverride;

    public ConcurrentBag<Node> Children = [];

    public ConcurrentBag<Node> References = [];

    /// <summary>The bundle in which the module has been found, for those that contain code.</summary>
    internal Bundle? Host { get; set; }

    /// <summary>
    /// Content hash of this module's source (after define/env substitution).
    /// </summary>
    public string? ContentHash { get; set; }

    /// <summary>
    /// Post-order index assigned during graph traversal. Higher values mean
    /// the module was processed later in the DFS. CSS modules use this to
    /// determine their output order relative to their importing JS modules.
    /// Null until assigned by <see cref="Traverse"/>.
    /// </summary>
    public int PostOrderIndex { get; set; } = -1;
}
