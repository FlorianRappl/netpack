namespace NetPack.Graph.Bundles;

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetPack.Fragments;
using NetPack.Graph.Astro;
using NetPack.Json;

/// <summary>A page (or another text file) that was rendered at build time.</summary>
internal sealed partial class PageBundle(BundlerContext context, Node root, BundleFlags flags) : Bundle(context, root, flags)
{
    [GeneratedRegex(@"</head\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex EndOfHead();

    public override Task<Stream> CreateStream(OutputOptions options)
        => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(Stringify(options))));

    private string Stringify(OutputOptions options)
    {
        var fragment = _context.PageFragments[Root];
        var html = fragment.Html;

        if (Type == ".html")
        {
            html = InsertInHead(html, CreateHead(fragment, options));
        }

        html = AstroToken.Replace(html, token => fragment.Replacements.TryGetValue(token, out var node) ? GetUrl(node, options) : token.ToString());

        if (options.IsReloading && Type == ".html")
        {
            var script = $"<script>{HtmlBundle.HmrClient}</script>";
            var end = html.LastIndexOf("</body", StringComparison.OrdinalIgnoreCase);
            html = end < 0 ? html + script : html.Insert(end, script);
        }

        return html;
    }

    /// <summary>The styles come last, i.e. after those of other servers.</summary>
    internal static string InsertInHead(string html, string content)
    {
        if (content.Length == 0)
        {
            return html;
        }

        var match = EndOfHead().Match(html);
        return html.Insert(match.Success ? match.Index : FindStart(html), content);
    }

    /// <summary>The head is optional, just like everything else in front of the content.</summary>
    private static int FindStart(string html)
    {
        var position = 0;

        while (true)
        {
            var next = position;

            while (next < html.Length && char.IsWhiteSpace(html[next]))
            {
                next++;
            }

            if (Has("<!--"))
            {
                var end = html.IndexOf("-->", next, StringComparison.Ordinal);
                next = end < 0 ? html.Length : end + 3;
            }
            else if (Has("<!doctype") || HasTag("<html") || HasTag("<head"))
            {
                next = FindTagEnd(html, next);
            }
            else
            {
                return position;
            }

            position = next;

            bool Has(string text) => string.Compare(html, next, text, 0, text.Length, StringComparison.OrdinalIgnoreCase) == 0;

            bool HasTag(string text) => Has(text) && next + text.Length is var end && end < html.Length && (html[end] is '>' or '/' || char.IsWhiteSpace(html[end]));
        }
    }

    private static int FindTagEnd(string html, int start)
    {
        var quote = '\0';

        for (var i = start; i < html.Length; i++)
        {
            if (quote != '\0')
            {
                quote = html[i] == quote ? '\0' : quote;
            }
            else if (html[i] is '"' or '\'')
            {
                quote = html[i];
            }
            else if (html[i] == '>')
            {
                return i + 1;
            }
        }

        return html.Length;
    }

    private string CreateHead(PageFragment fragment, OutputOptions options)
    {
        var sb = new StringBuilder();

        if (_context.Shared.Count > 0)
        {
            var imports = _context.Shared.Distinct().Order(StringComparer.Ordinal).ToDictionary(m => m, m => Helpers.PublicUrl(options.PublicPath, $"{Helpers.ToFileName(m)}.js"));
            sb.Append("<script type=\"importmap\">").Append(JsonSerializer.Serialize(new Importmap { Imports = imports }, SourceGenerationContext.Default.Importmap)).Append("</script>");
        }

        if (options.EnableModulePreload)
        {
            foreach (var chunk in FindSharedChunks(fragment))
            {
                sb.Append("<link rel=\"modulepreload\" href=\"").Append(Escape(Helpers.PublicUrl(options.PublicPath, chunk.GetFileName()))).Append("\">");
            }
        }

        if (fragment.Styles is { } styles)
        {
            if (_context.CssMode == CssMode.Style)
            {
                // The page must not take a part of the text for the end of the element.
                var text = CssWriter.Write(_context, styles, options.IsOptimizing, node => GetUrl(node, options));
                sb.Append("<style>").Append(text.Replace("</", "<\\/")).Append("</style>");
            }
            else
            {
                sb.Append("<link rel=\"stylesheet\" href=\"").Append(Escape(GetUrl(styles, options))).Append("\">");
            }
        }

        return sb.ToString();
    }

    private IEnumerable<Bundle> FindSharedChunks(PageFragment fragment)
    {
        var modules = fragment.Replacements.Values
            .Select(m => _context.Bundles.GetValueOrDefault(m))
            .OfType<JsBundle>()
            .SelectMany(m => m.Items)
            .ToHashSet();
        return _context.Bundles.Values
            .Where(m => m.IsShared && modules.Contains(m.Root))
            .OrderBy(m => m.Name, StringComparer.Ordinal);
    }

    private string GetUrl(Node node, OutputOptions options)
        => TryGetInlineDataUri(node, options) ?? Helpers.PublicUrl(options.PublicPath, GetReference(node));

    private static string Escape(string value) => value.Replace("&", "&amp;").Replace("\"", "&quot;");
}
