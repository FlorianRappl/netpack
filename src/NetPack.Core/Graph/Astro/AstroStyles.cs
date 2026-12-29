namespace NetPack.Graph.Astro;

using System;
using System.Collections.Generic;
using System.Text;
using AngleSharp.Css;
using AngleSharp.Css.Dom;

/// <summary>
/// Limits the styles of an <c>.astro</c> component to its own elements. Contrary to Vue,
/// where only the last part of a selector is affected, all of them have to belong to the
/// component, unless they are within <c>:global()</c>.
/// </summary>
internal static class AstroStyles
{
    /// <summary>Requires the attribute (e.g. <c>[data-astro-cid-1a2b3c]</c>) in all rules.</summary>
    public static string Scope(string css, string attribute)
    {
        var (imports, start) = CssReferences.ReadImports(css);
        var sheet = CssWriter.Parse(css[start..]);
        Apply(sheet.Rules, attribute, isNested: false);
        var sb = new StringBuilder();

        foreach (var import in imports)
        {
            sb.Append(import.Text).Append('\n');
        }

        return sb.Append(CssWriter.Print(sheet, false)).ToString();
    }

    private static void Apply(IEnumerable<ICssRule> rules, string attribute, bool isNested)
    {
        foreach (var rule in rules)
        {
            if (rule is ICssStyleRule style)
            {
                // Whatever is nested belongs to a rule that is limited already.
                var selector = ScopeSelector(style.SelectorText, isNested ? "" : attribute);

                if (selector != style.SelectorText)
                {
                    style.SelectorText = selector;
                }

                Apply(style.Rules, attribute, isNested: true);
            }
            else if (rule is ICssGroupingRule grouping)
            {
                Apply(grouping.Rules, attribute, isNested);
            }
        }
    }

    /// <summary>Adds the attribute to each part of a selector, in front of its
    /// pseudo-classes.</summary>
    internal static string ScopeSelector(string selector, string attribute)
    {
        const string global = ":global(";
        var sb = new StringBuilder(selector.Length + attribute.Length);
        var i = 0;

        while (i < selector.Length)
        {
            if (IsCombinator(selector[i]))
            {
                sb.Append(selector[i++]);
                continue;
            }

            // What the elements are called, i.e. everything up to the first `:`.
            var start = i;

            while (i < selector.Length && !IsCombinator(selector[i]) && selector[i] != ':')
            {
                i = Skip(selector, i);
            }

            var name = selector[start..i];
            var isGlobal = name.Length == 0 && string.CompareOrdinal(selector, i, global, 0, global.Length) == 0;
            var isDocument = name.Length == 0 && string.CompareOrdinal(selector, i, ":root", 0, 5) == 0 || IsDocument(name);

            sb.Append(name == "*" && attribute.Length > 0 ? "" : name);

            if (!isGlobal && !isDocument)
            {
                sb.Append(attribute);
            }

            while (i < selector.Length && !IsCombinator(selector[i]))
            {
                var part = i;
                i = Skip(selector, i);

                if (string.CompareOrdinal(selector, part, global, 0, global.Length - 1) == 0 && selector[part..i] == ":")
                {
                    var end = i + global.Length - 2;
                    var close = Skip(selector, end);

                    if (end < selector.Length && selector[end] == '(')
                    {
                        sb.Append(selector, end + 1, Math.Max(0, close - end - 2));
                        i = close;
                        continue;
                    }
                }

                sb.Append(selector, part, i - part);
            }
        }

        return sb.ToString();
    }

    // There is only one of them, and usually it is not part of the component.
    private static bool IsDocument(string name)
    {
        foreach (var tag in (ReadOnlySpan<string>)["html", "body"])
        {
            if (name.StartsWith(tag, StringComparison.OrdinalIgnoreCase) && (name.Length == tag.Length || name[tag.Length] is '.' or '#' or '['))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCombinator(char c) => char.IsWhiteSpace(c) || c is '>' or '+' or '~' or ',' or '|';

    /// <summary>Moves on by a character, or by everything that belongs together.</summary>
    private static int Skip(string text, int i)
    {
        switch (text[i])
        {
            case '(' or '[':
                var depth = 0;

                do
                {
                    depth += text[i] switch { '(' or '[' => 1, ')' or ']' => -1, _ => 0 };
                    i = SkipText(text, i);
                }
                while (i < text.Length && depth > 0);

                return i;

            default:
                return SkipText(text, i);
        }
    }

    // A character may be escaped or start a string.
    private static int SkipText(string text, int i)
    {
        if (text[i] is '"' or '\'')
        {
            var quote = text[i++];

            while (i < text.Length && text[i] != quote)
            {
                i += text[i] == '\\' ? 2 : 1;
            }
        }
        else if (text[i] == '\\')
        {
            i++;
        }

        return Math.Min(i + 1, text.Length);
    }
}
