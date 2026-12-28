namespace NetPack.Graph;

using System.Collections.Generic;
using System.Text;

/// <summary>
/// A statement in front of the rules of a stylesheet: either an <c>@import</c>, or (if
/// there is no <paramref name="Specifier"/>) something that has to keep its position
/// among them, i.e. <c>@layer reset, base;</c>.
/// </summary>
public sealed record CssImport(string Text, string? Specifier = null, string Conditions = "");

/// <summary>
/// Finds what a stylesheet refers to. This works on the text, because a <c>url()</c> may
/// occur nearly everywhere: several times in a value, in a custom property, within any
/// at-rule, or in syntax that is newer than the parser.
/// </summary>
internal static class CssReferences
{
    /// <summary>
    /// Calls <paramref name="replace"/> with every URL and puts what it returns in place
    /// of it. The text stays as it is where that is null.
    /// </summary>
    public static string Rewrite(string css, Func<string, string?> replace)
    {
        // Most stylesheets do not refer to anything.
        if (!css.Contains("url(", StringComparison.OrdinalIgnoreCase) && !css.Contains("image-set(", StringComparison.OrdinalIgnoreCase))
        {
            return css;
        }

        var result = new StringBuilder(css.Length);
        var functions = new Stack<bool>(); // tells whether a string in there is a URL
        var copied = 0;
        var i = 0;

        while (i < css.Length)
        {
            var start = i;
            var c = css[i];

            if (c == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                i = SkipComment(css, i);
            }
            else if (c is '"' or '\'')
            {
                i = SkipString(css, i);

                if (functions.TryPeek(out var isUrl) && isUrl)
                {
                    Replace(start, Unescape(css.AsSpan(start + 1, Math.Max(0, i - start - 2))), "");
                }
            }
            else if (c == '\\')
            {
                i += 2;
            }
            else if (IsNamePart(c))
            {
                while (i < css.Length && (IsNamePart(css[i]) || css[i] == '\\'))
                {
                    i += css[i] == '\\' ? 2 : 1;
                }

                i = Math.Min(i, css.Length);

                if (i < css.Length && css[i] == '(')
                {
                    var name = css.AsSpan(start, i - start);

                    if (name.Equals("url", StringComparison.OrdinalIgnoreCase) && ReadUrl(css, i + 1, out var end) is { } url)
                    {
                        i = end;
                        Replace(start, url, "url");
                    }
                    else
                    {
                        functions.Push(name.EndsWith("image-set", StringComparison.OrdinalIgnoreCase));
                        i++;
                    }
                }
            }
            else
            {
                if (c == '(')
                {
                    functions.Push(false);
                }
                else if (c == ')')
                {
                    functions.TryPop(out _);
                }

                i++;
            }
        }

        return result.Append(css, copied, css.Length - copied).ToString();

        void Replace(int start, string url, string function)
        {
            if (replace(url) is { } replacement)
            {
                result.Append(css, copied, start - copied);
                result.Append(function.Length > 0 ? $"{function}({Quote(replacement)})" : Quote(replacement));
                copied = i;
            }
        }
    }

    /// <summary>
    /// Takes the statements off that have to be in front of all rules. Returns them and
    /// the position at which the rules start. A <c>@charset</c> is skipped, since the
    /// output is UTF-8 in any case.
    /// </summary>
    public static (IReadOnlyList<CssImport> Imports, int Start) ReadImports(string css)
    {
        var imports = new List<CssImport>();
        var i = 0;

        while (true)
        {
            var start = SkipSpace(css, i);

            if (start >= css.Length || css[start] != '@')
            {
                break;
            }

            var end = SkipStatement(css, start);

            // Has a block, so it is a rule, or it is incomplete.
            if (end > css.Length || css[end - 1] != ';')
            {
                break;
            }

            var text = css[start..end];

            if (HasName(text, "import"))
            {
                imports.Add(ReadImport(text));
            }
            else if (HasName(text, "layer"))
            {
                imports.Add(new CssImport(text));
            }
            else if (!HasName(text, "charset"))
            {
                break;
            }

            i = end;
        }

        return (imports, i);
    }

    /// <summary>Encodes a CSS string.</summary>
    public static string Quote(string value)
    {
        var sb = new StringBuilder(value.Length + 2).Append('"');

        foreach (var c in value)
        {
            if (c is '"' or '\\')
            {
                sb.Append('\\').Append(c);
            }
            else if (c < ' ')
            {
                sb.Append('\\').Append(((int)c).ToString("x")).Append(' ');
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.Append('"').ToString();
    }

    /// <summary>Tells whether a URL is not about a file of the project, e.g. because it has
    /// a scheme (<c>data:</c>, <c>https:</c>) or is a fragment of the document.</summary>
    public static bool IsForeign(string url)
    {
        if (url.Length == 0 || url[0] is '#' or '?' || url.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        var colon = url.IndexOf(':');

        // A single letter is a drive.
        return colon > 1 && char.IsAsciiLetter(url[0]) && url.AsSpan(0, colon).IndexOfAnyExcept(SchemeCharacters) < 0;
    }

    private static readonly System.Buffers.SearchValues<char> SchemeCharacters
        = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+.-");

    private static CssImport ReadImport(string text)
    {
        var i = SkipSpace(text, "@import".Length);
        string? url = null;
        var end = i;

        if (i < text.Length && text[i] is '"' or '\'')
        {
            end = SkipString(text, i);
            url = Unescape(text.AsSpan(i + 1, Math.Max(0, end - i - 2)));
        }
        else if (string.Compare(text, i, "url(", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
        {
            url = ReadUrl(text, i + 4, out end);
        }

        return url is null
            ? new CssImport(text)
            : new CssImport(text, url, text[end..^1].Trim());
    }

    private static bool HasName(string statement, string name)
        => string.Compare(statement, 1, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
            && (statement.Length <= name.Length + 1 || !IsNamePart(statement[name.Length + 1]));

    // Up to and including the `;` that ends it, or the `{` that starts its block.
    private static int SkipStatement(string css, int i)
    {
        var depth = 0;

        while (i < css.Length)
        {
            switch (css[i])
            {
                case '/' when i + 1 < css.Length && css[i + 1] == '*':
                    i = SkipComment(css, i);
                    continue;
                case '"' or '\'':
                    i = SkipString(css, i);
                    continue;
                case '\\':
                    i++;
                    break;
                case '(':
                    // An unquoted URL may contain a semicolon.
                    if (i >= 3 && string.Compare(css, i - 3, "url", 0, 3, StringComparison.OrdinalIgnoreCase) == 0 && ReadUrl(css, i + 1, out var end) is not null)
                    {
                        i = end;
                        continue;
                    }

                    depth++;
                    break;
                case ')':
                    depth--;
                    break;
                case ';' when depth <= 0:
                case '{' when depth <= 0:
                    return i + 1;
            }

            i++;
        }

        return css.Length + 1;
    }

    private static int SkipSpace(string css, int i)
    {
        while (i < css.Length)
        {
            if (char.IsWhiteSpace(css[i]) || css[i] == '\uFEFF')
            {
                i++;
            }
            else if (css[i] == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                i = SkipComment(css, i);
            }
            else
            {
                break;
            }
        }

        return i;
    }

    private static int SkipComment(string css, int i)
    {
        var end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
        return end < 0 ? css.Length : end + 2;
    }

    private static int SkipString(string css, int i)
    {
        var quote = css[i++];

        while (i < css.Length && css[i] != quote)
        {
            i += css[i] == '\\' ? 2 : 1;
        }

        return Math.Min(i + 1, css.Length);
    }

    // Reads what is between the parentheses. Null if that is not just a URL.
    private static string? ReadUrl(string css, int i, out int end)
    {
        while (i < css.Length && char.IsWhiteSpace(css[i]))
        {
            i++;
        }

        end = i;

        if (i >= css.Length)
        {
            return null;
        }

        string url;

        if (css[i] is '"' or '\'')
        {
            var next = SkipString(css, i);
            url = Unescape(css.AsSpan(i + 1, Math.Max(0, next - i - 2)));
            i = next;

            while (i < css.Length && char.IsWhiteSpace(css[i]))
            {
                i++;
            }
        }
        else
        {
            var start = i;

            while (i < css.Length && css[i] != ')')
            {
                i += css[i] == '\\' ? 2 : 1;
            }

            i = Math.Min(i, css.Length);
            url = Unescape(css.AsSpan(start, i - start).TrimEnd());
        }

        if (i >= css.Length || css[i] != ')')
        {
            return null;
        }

        end = i + 1;
        return url;
    }

    private static string Unescape(ReadOnlySpan<char> text)
    {
        if (!text.Contains('\\'))
        {
            return text.ToString();
        }

        var sb = new StringBuilder(text.Length);

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\')
            {
                sb.Append(text[i]);
                continue;
            }

            var start = ++i;

            while (i < text.Length && i < start + 6 && char.IsAsciiHexDigit(text[i]))
            {
                i++;
            }

            if (i > start)
            {
                var code = Convert.ToInt32(text[start..i].ToString(), 16);
                sb.Append(Rune.IsValid(code) && code != 0 ? new Rune(code).ToString() : "\uFFFD");

                // One space ends the number, and is not part of the text.
                if (i >= text.Length || !char.IsWhiteSpace(text[i]))
                {
                    i--;
                }
            }
            else if (i < text.Length && text[i] != '\n')
            {
                sb.Append(text[i]);
            }
        }

        return sb.ToString();
    }

    private static bool IsNamePart(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' || c >= 0x80;
}
