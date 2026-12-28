namespace NetPack.Graph.Bundles;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using AngleSharp.Html;

/// <summary>
/// Turns the literal text of JSX, as it is written in the source, into the string that
/// is rendered.
/// </summary>
internal static class JsxLiterals
{
    /// <summary>
    /// Applies the whitespace rules of JSX to the text between two tags: line breaks and
    /// the indentation around them only format the source, so each line is trimmed there,
    /// empty lines vanish and the remaining ones are joined by a space. All other spaces
    /// count, e.g. the one in <c>&lt;b /&gt; &lt;i /&gt;</c>. Returns null if nothing is left.
    /// </summary>
    public static string? NormalizeText(string text)
    {
        var lines = text.Split(LineBreaks, StringSplitOptions.None);
        var parts = new List<string>(lines.Length);

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            if (i > 0)
            {
                line = line.TrimStart(' ', '\t');
            }

            if (i < lines.Length - 1)
            {
                line = line.TrimEnd(' ', '\t');
            }

            if (line.Length > 0)
            {
                parts.Add(line);
            }
        }

        return parts.Count > 0 ? DecodeEntities(string.Join(' ', parts)) : null;
    }

    /// <summary>
    /// Decodes HTML entities (<c>&amp;nbsp;</c>, <c>&amp;#169;</c>, <c>&amp;#xA9;</c>).
    /// Anything that merely looks like one is left alone.
    /// </summary>
    public static string DecodeEntities(string text)
    {
        var start = text.IndexOf('&');

        if (start < 0)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        var position = 0;

        while (start >= 0)
        {
            var end = text.IndexOf(';', start);

            if (end < 0)
            {
                break;
            }

            if (Decode(text.AsSpan(start + 1, end - start - 1)) is { } decoded)
            {
                sb.Append(text, position, start - position).Append(decoded);
                position = end + 1;
                start = text.IndexOf('&', position);
            }
            else
            {
                start = text.IndexOf('&', start + 1);
            }
        }

        return sb.Append(text, position, text.Length - position).ToString();
    }

    private static string? Decode(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name.Length > 32)
        {
            return null;
        }

        if (name[0] != '#')
        {
            foreach (var c in name)
            {
                if (!char.IsAsciiLetterOrDigit(c))
                {
                    return null;
                }
            }

            return HtmlEntityProvider.Resolver.GetSymbol($"{name};");
        }

        var isHex = name.Length > 1 && name[1] is 'x' or 'X';
        var isNumber = isHex
            ? int.TryParse(name[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
            : int.TryParse(name[1..], NumberStyles.None, CultureInfo.InvariantCulture, out code);

        return isNumber && Rune.IsValid(code) ? new Rune(code).ToString() : null;
    }

    private static readonly string[] LineBreaks = ["\r\n", "\n", "\r"];
}
