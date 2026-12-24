namespace NetPack.Graph;

using System.Collections.Generic;
using System.Linq;
using System.Text;
using AngleSharp;
using AngleSharp.Css;
using AngleSharp.Css.Dom;
using AngleSharp.Css.Parser;
using NetPack.Fragments;

/// <summary>
/// Writes a stylesheet along with everything it imports. The imported ones are put in
/// place of the <c>@import</c>, so that a page does not have to load one after the other.
/// </summary>
internal static class CssWriter
{
    // Internal URLs, see CssVisitor and GetText.
    private const string SizePrefix = "netpack-size:";
    private const string ReferencePrefix = "netpack-ref:";

    /// <summary>A stylesheet without any rules.</summary>
    public static ICssStyleSheet Empty { get; } = new CssParser().ParseStyleSheet("");

    /// <summary>Parses a stylesheet. As this is done in parallel, each one has a context of its
    /// own: AngleSharp changes it for every rule that is nested in another one.</summary>
    public static ICssStyleSheet Parse(string css)
    {
        var context = new BrowsingContext(Configuration.Default.WithCss());
        var parser = new CssParser(new CssParserOptions
        {
            IsIncludingUnknownRules = true,
            IsIncludingUnknownDeclarations = true,
            IsToleratingInvalidSelectors = true,
        }, context);
        return parser.ParseStyleSheet(css);
    }

    /// <summary>
    /// Creates the text of the given stylesheet, where <paramref name="getUrl"/> provides
    /// the location of the files it refers to.
    /// </summary>
    public static string Write(BundlerContext context, Node root, bool minify, Func<Node, string> getUrl)
    {
        var head = new List<string>();
        var body = new List<(Node? Node, string Text, string Conditions)>();
        Collect(context, root, [], [], head, body);

        // Importing something again moves it to the end, i.e. all but the last one have no
        // effect. For the names of layers it is the first one that counts.
        var seen = new HashSet<(Node?, string)>();
        var kept = new List<string>();

        for (var i = body.Count - 1; i >= 0; i--)
        {
            var (node, text, conditions) = body[i];

            if (node is null)
            {
                kept.Add(text);
            }
            else if (seen.Add((node, conditions)))
            {
                kept.Add(Wrap(Print(context.CssFragments[node], minify, getUrl), conditions, minify));
            }
        }

        kept.Reverse();
        return string.Join(minify ? "" : "\n", head.Concat(kept).Where(m => m.Length > 0));
    }

    /// <summary>
    /// Creates the text with a placeholder for every reference (its index is passed to
    /// <see cref="GetReferenceName"/>), for a use where the locations are not known until
    /// later.
    /// </summary>
    public static (string Text, IReadOnlyList<Node> References) GetText(BundlerContext context, Node root)
    {
        var references = new List<Node>();
        var text = Write(context, root, true, node =>
        {
            var index = references.IndexOf(node);

            if (index < 0)
            {
                index = references.Count;
                references.Add(node);
            }

            return GetReferenceName(index);
        });

        return (text, references);
    }

    public static string GetReferenceName(int index) => $"{ReferencePrefix}{index}:";

    /// <summary>Marks an image that is only needed in the given size.</summary>
    public static string GetSizedUrl(string url, int? width, int? height)
        => $"{SizePrefix}{width}x{height}:{url}";

    /// <summary>The counterpart of <see cref="GetSizedUrl"/>.</summary>
    public static (string Url, int? Width, int? Height) ReadSizedUrl(string url)
    {
        if (!url.StartsWith(SizePrefix, StringComparison.Ordinal))
        {
            return (url, null, null);
        }

        var end = url.IndexOf(':', SizePrefix.Length);
        var size = url[SizePrefix.Length..end].Split('x');
        return (url[(end + 1)..], Read(size[0]), Read(size[1]));

        static int? Read(string value) => value.Length > 0 ? int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Separates what only matters to the browser (<c>#icon</c> of a sprite,
    /// <c>?#iefix</c> of a font) from the path of a file.</summary>
    public static (string Path, string Suffix) SplitUrl(string url)
    {
        var index = url.IndexOf('#');

        if (index < 0)
        {
            return (url, "");
        }

        return index > 0 && url[index - 1] == '?' ? (url[..(index - 1)], url[(index - 1)..]) : (url[..index], url[index..]);
    }

    /// <summary>
    /// Writes the rules of a stylesheet. Contrary to the stylesheet itself, this includes
    /// nested rules.
    /// </summary>
    public static string Print(ICssStyleSheet sheet, bool minify)
        => string.Join(minify ? "" : "\n", sheet.Rules.Select(rule => Print(rule, minify)).Where(m => m.Length > 0));

    private static string Print(CssFragment fragment, bool minify, Func<Node, string> getUrl)
        => CssReferences.Rewrite(Print(fragment.Stylesheet, minify), url =>
        {
            var original = ReadSizedUrl(url).Url;

            return fragment.Replacements.TryGetValue(url, out var node)
                ? string.Concat(getUrl(node), SplitUrl(original).Suffix)
                : original != url ? original : null;
        });

    private static string Print(ICssRule rule, bool minify)
    {
        var formatter = minify ? new MinifyStyleFormatter() : CssStyleFormatter.Instance;

        if (!HasNestedRules(rule))
        {
            var text = rule.ToCss(formatter);
            // Some rules are considered empty by the formatter although they are not.
            return text.Length > 0 || rule is ICssStyleRule or ICssGroupingRule ? text : rule.ToCss(CssStyleFormatter.Instance);
        }

        var (rules, start) = rule is ICssStyleRule style
            ? (style.Rules, style.Style.Length > 0 ? rule.ToCss(formatter).TrimEnd()[..^1].TrimEnd() + ";" : $"{style.SelectorText} {{")
            : (((ICssGroupingRule)rule).Rules, GetHeader(rule));
        var sb = new StringBuilder(minify ? start.Replace(" {", "{") : start);

        foreach (var nested in rules)
        {
            sb.Append(minify ? "" : " ").Append(Print(nested, minify));
        }

        return sb.Append(minify ? "}" : " }").ToString();
    }

    private static string GetHeader(ICssRule rule)
    {
        var text = rule.ToCss(CssStyleFormatter.Instance);
        return text[..(text.IndexOf('{') + 1)];
    }

    private static bool HasNestedRules(ICssRule rule) => rule switch
    {
        ICssStyleRule style => style.Rules.Length > 0,
        ICssGroupingRule group => group.Rules.Any(HasNestedRules),
        _ => false,
    };

    private static void Collect(
        BundlerContext context, Node node, List<Node> path, List<string> conditions,
        List<string> head, List<(Node? Node, string Text, string Conditions)> body)
    {
        if (path.Contains(node) || !context.CssFragments.TryGetValue(node, out var fragment))
        {
            return; // imports itself
        }

        path.Add(node);

        foreach (var import in fragment.Imports)
        {
            if (import.Specifier is null)
            {
                if (conditions.Count == 0 && body.Count == 0)
                {
                    head.Add(import.Text);
                }
                else
                {
                    body.Add((null, Wrap(import.Text, string.Join('\0', conditions), true), ""));
                }
            }
            else if (fragment.ImportedSheets.TryGetValue(import, out var target))
            {
                conditions.Add(import.Conditions);
                Collect(context, target, path, conditions, head, body);
                conditions.RemoveAt(conditions.Count - 1);
            }
            else if (!head.Contains(import.Text))
            {
                // Comes from elsewhere. Only allowed in front of all rules.
                head.Add(import.Text);
            }
        }

        path.RemoveAt(path.Count - 1);
        body.Add((node, "", string.Join('\0', conditions)));
    }

    /// <summary>
    /// Applies the conditions of the imports that lead to a stylesheet, for instance
    /// <c>layer(base) supports(display: grid) screen</c>, with the outermost one first.
    /// </summary>
    private static string Wrap(string css, string conditions, bool minify)
    {
        if (css.Length == 0)
        {
            return css;
        }

        foreach (var condition in conditions.Split('\0').Reverse())
        {
            var rest = condition.Trim();

            if (rest.Length == 0)
            {
                continue;
            }

            var layer = Take(ref rest, "layer");
            var supports = Take(ref rest, "supports");

            if (layer is not null)
            {
                css = Block($"@layer {layer}".TrimEnd(), css);
            }

            if (supports is not null)
            {
                css = Block($"@supports ({supports})", css);
            }

            if (rest.Length > 0)
            {
                css = Block($"@media {rest}", css);
            }
        }

        return css;

        string Block(string prelude, string content) => minify ? $"{prelude}{{{content}}}" : $"{prelude} {{\n{content}\n}}";
    }

    // Removes `name` or `name(…)` from the start of the text and returns its argument.
    private static string? Take(ref string text, string name)
    {
        if (!text.StartsWith(name, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (text.Length == name.Length || char.IsWhiteSpace(text[name.Length]))
        {
            text = text[name.Length..].TrimStart();
            return "";
        }

        if (text[name.Length] != '(')
        {
            return null;
        }

        var depth = 0;

        for (var i = name.Length; i < text.Length; i++)
        {
            if (text[i] == '(')
            {
                depth++;
            }
            else if (text[i] == ')' && --depth == 0)
            {
                var argument = text[(name.Length + 1)..i].Trim();
                text = text[(i + 1)..].TrimStart();
                return argument;
            }
        }

        return null;
    }
}
