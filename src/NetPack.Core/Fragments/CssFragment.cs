namespace NetPack.Fragments;

using System.Collections.Generic;
using AngleSharp.Css.Dom;
using NetPack.Graph;

public class CssFragment(
    Node root, ICssStyleSheet stylesheet, IDictionary<string, Node> replacements,
    IReadOnlyList<CssImport>? imports = null, IReadOnlyDictionary<CssImport, Node>? importedSheets = null)
{
    public Node Root => root;

    public ICssStyleSheet Stylesheet => stylesheet;

    /// <summary>The files behind the URLs in the stylesheet, by the URL as it is written
    /// there.</summary>
    public IDictionary<string, Node> Replacements => replacements;

    /// <summary>What comes in front of the rules, which is not part of the
    /// <see cref="Stylesheet"/>.</summary>
    public IReadOnlyList<CssImport> Imports => imports ?? [];

    /// <summary>The stylesheets that are imported, unless they come from elsewhere.</summary>
    public IReadOnlyDictionary<CssImport, Node> ImportedSheets { get; } = importedSheets ?? new Dictionary<CssImport, Node>();

    /// <summary>
    /// Content hash of the CSS source (after preprocessor transpilation).
    /// </summary>
    public string? ContentHash { get; set; }
}
