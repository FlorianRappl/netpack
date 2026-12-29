namespace NetPack.Graph;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// A pattern for the names of files, e.g. <c>./pages/**/*.{js,ts}</c>. It is split at the
/// first part that is not just a name. What is in front of it is a directory, which is where
/// the search starts, so characters that would mean something in a pattern are fine there.
/// </summary>
internal sealed class GlobPattern
{
    private static readonly char[] Magic = ['*', '?', '[', ']', '{', '}'];

    private readonly Regex _regex;

    private GlobPattern(string directory, Regex regex, bool isNegated)
    {
        Directory = directory;
        _regex = regex;
        IsNegated = isNegated;
    }

    /// <summary>The absolute path of the directory that contains all matches.</summary>
    public string Directory { get; }

    /// <summary>True if the pattern excludes what it matches.</summary>
    public bool IsNegated { get; }

    /// <summary>Parses a pattern.</summary>
    /// <param name="pattern">Starts with <c>./</c>, <c>../</c>, <c>/</c> or <c>**/</c>, after
    /// a <c>!</c> if it is negated.</param>
    /// <param name="directory">What the pattern is relative to.</param>
    /// <param name="root">What it is relative to if it starts with a <c>/</c>.</param>
    /// <param name="withHidden">Whether <c>*</c> also stands for a name like <c>.git</c>.</param>
    /// <returns>Null if it is not valid.</returns>
    public static GlobPattern? Parse(string pattern, string directory, string root, bool withHidden)
    {
        var isNegated = pattern.StartsWith('!');
        var text = isNegated ? pattern[1..] : pattern;

        if (text.StartsWith('/'))
        {
            (directory, text) = (root, text[1..]);
        }
        else if (text.StartsWith("**/", StringComparison.Ordinal))
        {
            // Any file of the project. As an exclusion, it does not matter where a file is.
            directory = isNegated ? Path.GetPathRoot(directory)! : root;
            withHidden |= isNegated;
        }
        else if (!text.StartsWith("./", StringComparison.Ordinal) && !text.StartsWith("../", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = text.Split('/');
        var count = parts.TakeWhile(m => m.IndexOfAny(Magic) < 0).Count();
        // The last one is the name of a file.
        count = Math.Min(count, parts.Length - 1);

        if (Translate(parts[count..], withHidden) is not { } expression)
        {
            return null;
        }

        var start = Path.GetFullPath(Path.Combine([directory, .. parts[..count].Where(m => m.Length > 0)]));
        return new GlobPattern(start, new Regex($"^{expression}$", RegexOptions.CultureInvariant), isNegated);
    }

    public bool IsMatch(string fileName)
    {
        var name = Path.GetRelativePath(Directory, fileName).Replace('\\', '/');
        return !name.StartsWith("../", StringComparison.Ordinal) && _regex.IsMatch(name);
    }

    private static string? Translate(string[] parts, bool withHidden)
    {
        var result = new StringBuilder();
        var visible = withHidden ? "" : @"(?!\.)";

        for (var i = 0; i < parts.Length; i++)
        {
            var isLast = i == parts.Length - 1;

            if (parts[i] == "**")
            {
                result.Append($"(?:{visible}[^/]+/)*");

                if (isLast)
                {
                    result.Append($"{visible}[^/]+");
                }

                continue;
            }

            if (parts[i].Length == 0 || !TryTranslate(parts[i], visible, result))
            {
                return null;
            }

            if (!isLast)
            {
                result.Append('/');
            }
        }

        return result.ToString();
    }

    private static bool TryTranslate(string part, string visible, StringBuilder result)
    {
        var depth = 0;

        if (part[0] is '*' or '?' or '[')
        {
            result.Append(visible);
        }

        for (var i = 0; i < part.Length; i++)
        {
            // `!(a|b)` and the like. It would not match anything without a hint why.
            if (part[i] is '!' or '?' or '*' or '+' or '@' && i + 1 < part.Length && part[i + 1] == '(')
            {
                return false;
            }

            switch (part[i])
            {
                case '*':
                    result.Append("[^/]*");
                    break;
                case '?':
                    result.Append("[^/]");
                    break;
                case '{':
                    result.Append("(?:");
                    depth++;
                    break;
                case '}' when depth > 0:
                    result.Append(')');
                    depth--;
                    break;
                case ',' when depth > 0:
                    result.Append('|');
                    break;
                case '[' when part.IndexOf(']', i + 1) is var end && end > i + 1:
                    var content = part[(i + 1)..end];
                    var isNegated = content[0] is '!' or '^';
                    var characters = (isNegated ? content[1..] : content).Replace(@"\", @"\\").Replace("[", @"\[");

                    if (characters.Length == 0)
                    {
                        return false;
                    }

                    result.Append($"[{(isNegated ? "^/" : "")}{characters}]");
                    i = end;
                    break;
                default:
                    result.Append(Regex.Escape(part[i].ToString()));
                    break;
            }
        }

        // Something like `{a/b,c}` has been taken apart.
        return depth == 0;
    }
}
