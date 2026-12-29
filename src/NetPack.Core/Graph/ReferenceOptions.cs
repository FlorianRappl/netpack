namespace NetPack.Graph;

using NetPack.Syntax.Ast;

/// <summary>What something refers to a file for.</summary>
internal enum ReferenceKind
{
    /// <summary>Its content, in whatever way its type provides that.</summary>
    Content,

    /// <summary>Its location: <c>new URL("./file", import.meta.url)</c>.</summary>
    Url,

    /// <summary>To run it on its own, as in <c>new Worker(new URL(…))</c>.</summary>
    Script,

    /// <summary>The same for an ES module: <c>new Worker(…, { type: "module" })</c>.</summary>
    ModuleScript,
}

/// <summary>
/// The details of a reference besides the name of the file. <see cref="Width"/>,
/// <see cref="Height"/>, and <see cref="Format"/> are those of an image, see
/// <see cref="Node.VariantWidth"/>.
/// </summary>
internal readonly record struct ReferenceOptions(int? Width = null, int? Height = null, string? Format = null)
{
    public ReferenceKind Kind { get; init; }

    /// <summary>The import attributes, if there are any.</summary>
    public IReadOnlyList<ImportAttribute>? Attributes { get; init; }

    /// <summary>
    /// Whether the module can do without it, e.g. a <c>require</c> within a <c>try</c>, or
    /// a link to something that may be provided by the server. If it is missing, that is
    /// worth a warning but not an error.
    /// </summary>
    public bool IsOptional { get; init; }

    /// <summary>
    /// Whether an import or export statement is about more than the default export. This
    /// makes a difference for a file that is usually just a location, see <see cref="WasmModule"/>.
    /// </summary>
    public bool HasNames { get; init; }
}
