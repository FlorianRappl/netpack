namespace NetPack.Graph.Visitors;

using AngleSharp.Css.Dom;
using NetPack.Fragments;
using NetPack.Graph.Bundles;

class CssVisitor(
    Bundle bundle, Node current,
    Func<Bundle?, Node, string, (int? Width, int? Height, string? Format), Task<Node?>> report,
    Func<Bundle, Node, string, Task<Node?>> import)
{
    public async Task<CssFragment> FindChildren(ICssStyleSheet sheet, IReadOnlyList<CssImport> imports)
    {
        MarkSizedImages(sheet.Rules);

        var urls = new HashSet<string>();
        CssReferences.Rewrite(CssWriter.Print(sheet, true), url =>
        {
            urls.Add(url);
            return null;
        });

        var references = urls.Select(url =>
        {
            var (original, width, height) = CssWriter.ReadSizedUrl(url);
            return (url, Node: report(bundle, current, CssWriter.SplitUrl(original).Path, (width, height, null)));
        }).ToList();
        var sheets = imports.Where(m => m.Specifier is not null).Distinct()
            .Select(m => (Import: m, Node: import(bundle, current, m.Specifier!))).ToList();

        var replacements = new Dictionary<string, Node>();
        var importedSheets = new Dictionary<CssImport, Node>();

        foreach (var (url, task) in references)
        {
            // An `@import` that comes too late has no effect, so leave it.
            if (await task is { } node && node.Type != ".css")
            {
                replacements[url] = node;
            }
        }

        foreach (var (statement, task) in sheets)
        {
            if (await task is { } node)
            {
                importedSheets[statement] = node;
            }
        }

        return new CssFragment(current, sheet, replacements, imports, importedSheets);
    }

    private static void MarkSizedImages(IEnumerable<ICssRule> rules)
    {
        foreach (var rule in rules)
        {
            if (rule is ICssStyleRule style)
            {
                var (width, height, _) = GetBackgroundSizeVariant(style);

                if (width is not null || height is not null)
                {
                    // Only `background-image`/`background` (the properties a
                    // sibling `background-size` actually sizes) request a
                    // variant; other url()-bearing declarations in the same
                    // rule (e.g. a `cursor` or `list-style-image` that happens
                    // to share the rule) are left at their original size.
                    foreach (var decl in style.Style.Where(m => m.Name is "background-image" or "background").ToList())
                    {
                        decl.Value = CssReferences.Rewrite(decl.Value, url => CssReferences.IsForeign(url) ? null : CssWriter.GetSizedUrl(url, width, height));
                    }
                }

                MarkSizedImages(style.Rules);
            }
            else if (rule is ICssGroupingRule group)
            {
                MarkSizedImages(group.Rules);
            }
        }
    }

    /// <summary>
    /// Reads a `background-size` declaration in the same rule as a pixel
    /// width/height pair, so the rule's background image gets a resized variant
    /// matching the box it's painted into. Only literal `px` lengths are
    /// understood — keywords (`cover`, `contain`, `auto` alone) and relative
    /// units (`%`, `vw`, …) can't be resolved to an absolute pixel size at build
    /// time, so those leave the image at its original size.
    /// </summary>
    private static (int? Width, int? Height, string? Format) GetBackgroundSizeVariant(ICssStyleRule style)
    {
        // No CSS declaration maps to an output format — that only comes from a
        // `?format=` query string on the url() itself, parsed centrally in
        // Traverse.InnerProcess.
        foreach (var decl in style.Style)
        {
            if (decl.Name == "background-size")
            {
                var (width, height) = ParseBackgroundSize(decl.Value);
                return (width, height, null);
            }
        }

        return default;
    }

    private static (int? Width, int? Height) ParseBackgroundSize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return default;
        }

        var tokens = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var width = tokens.Length > 0 ? ParsePixelLength(tokens[0]) : null;
        var height = tokens.Length > 1 ? ParsePixelLength(tokens[1]) : null;
        return (width, height);
    }

    private static int? ParsePixelLength(string token)
    {
        return token.EndsWith("px", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(
                token[..^2],
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var pixels)
            && pixels > 0
                ? (int)Math.Round(pixels)
                : null;
    }
}