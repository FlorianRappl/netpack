namespace NetPack.Graph.Visitors;

using NetPack.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Tells what remains of a type at runtime, in the way that <c>emitDecoratorMetadata</c>
/// defines it. All that is needed for this is the outermost part of the type.
/// </summary>
internal static class TypeMetadata
{
    /// <summary>
    /// Provides the name of the constructor that stands for a type, e.g. <c>String</c>, or a
    /// (maybe qualified) name that has to be looked up. Null stands for <c>undefined</c>.
    /// </summary>
    public static string? GetName(string? type, bool isRest = false)
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(static m => GetName(m.type, m.isRest), (type, isRest));
        }

        if (isRest)
        {
            // The type of a single one: `...names: string[]`
            type = type?.Trim() is { } list && list.EndsWith("[]", StringComparison.Ordinal) ? list[..^2] : null;
        }

        if (type is null)
        {
            return "Object";
        }

        type = RemoveComments(type).Trim();

        if (Split(type, "=>").Count > 1 || type.StartsWith("new ", StringComparison.Ordinal) || type.StartsWith("new(", StringComparison.Ordinal))
        {
            return "Function";
        }

        if (HasWord(type, "extends"))
        {
            return "Object"; // depends on a condition
        }

        if (HasWord(type, "is") || type.StartsWith("asserts ", StringComparison.Ordinal))
        {
            return type.StartsWith("asserts ", StringComparison.Ordinal) ? null : "Boolean";
        }

        foreach (var separator in new[] { "|", "&" })
        {
            var parts = Split(type, separator).Where(m => m.Length > 0).ToList();

            if (parts.Count > 1)
            {
                // What may be missing is still of the same type.
                var names = parts.Where(m => m is not ("null" or "undefined" or "never")).Select(m => GetName(m)).Distinct().ToList();
                return names.Count == 1 ? names[0] : names.Count == 0 ? null : "Object";
            }

            if (parts.Count == 1 && parts[0] != type)
            {
                return GetName(parts[0]);
            }
        }

        if (type.StartsWith("readonly ", StringComparison.Ordinal))
        {
            return GetName(type[9..]);
        }

        if (type.EndsWith(']'))
        {
            var open = FindOpening(type);
            return open == 0 || type[(open + 1)..^1].Trim().Length == 0 ? "Array" : "Object";
        }

        if (type.StartsWith('(') && type.EndsWith(')'))
        {
            return GetName(type[1..^1]);
        }

        switch (type)
        {
            case "void" or "undefined" or "null" or "never":
                return null;
            case "string":
                return "String";
            case "number":
                return "Number";
            case "boolean" or "true" or "false":
                return "Boolean";
            case "bigint":
                return "BigInt";
            case "symbol" or "unique symbol":
                return "Symbol";
            case "any" or "unknown" or "object" or "this" or "":
                return "Object";
        }

        if (type[0] is '"' or '\'' or '`')
        {
            return "String";
        }

        if (char.IsAsciiDigit(type[0]) || type[0] == '-')
        {
            return type.EndsWith('n') ? "BigInt" : "Number";
        }

        var end = type.IndexOf('<');
        var name = string.Concat((end < 0 ? type : type[..end]).Where(m => !char.IsWhiteSpace(m)));
        var isName = name.Split('.').All(m => m.Length > 0 && !char.IsAsciiDigit(m[0]) && m.All(c => char.IsLetterOrDigit(c) || c is '_' or '$'))
            && !type.StartsWith("typeof ", StringComparison.Ordinal) && !type.StartsWith("keyof ", StringComparison.Ordinal);
        return isName ? name : "Object";
    }

    private static string RemoveComments(string type)
    {
        for (var start = type.IndexOf("/*", StringComparison.Ordinal); start >= 0; start = type.IndexOf("/*", StringComparison.Ordinal))
        {
            var end = type.IndexOf("*/", start + 2, StringComparison.Ordinal);
            type = end < 0 ? type[..start] : type.Remove(start, end + 2 - start);
        }

        return type.Contains("//", StringComparison.Ordinal) && !type.Contains('"') && !type.Contains('\'') && !type.Contains('`')
            ? string.Join('\n', type.Split('\n').Select(m => m.Split("//")[0]))
            : type;
    }

    // Only considers what is not within brackets or quotes.
    private static List<string> Split(string type, string separator)
    {
        var parts = new List<string>();
        var start = 0;

        foreach (var index in GetOutermost(type))
        {
            if (index >= start && string.CompareOrdinal(type, index, separator, 0, separator.Length) == 0)
            {
                parts.Add(type[start..index].Trim());
                start = index + separator.Length;
            }
        }

        parts.Add(type[start..].Trim());
        return parts;
    }

    private static bool HasWord(string type, string word)
        => GetOutermost(type).Any(i => i > 0 && char.IsWhiteSpace(type[i - 1]) && string.CompareOrdinal(type, i, word, 0, word.Length) == 0
            && i + word.Length < type.Length && char.IsWhiteSpace(type[i + word.Length]));

    private static int FindOpening(string type)
    {
        // The last one on the outside belongs to the bracket at the end.
        var result = 0;

        foreach (var index in GetOutermost(type))
        {
            if (type[index] == '[')
            {
                result = index;
            }
        }

        return result;
    }

    private static IEnumerable<int> GetOutermost(string type)
    {
        var depth = 0;
        var quote = '\0';

        for (var i = 0; i < type.Length; i++)
        {
            var c = type[i];

            if (quote != '\0')
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is ')' or ']' or '}' || (c == '>' && (i == 0 || type[i - 1] != '=')))
            {
                depth--;
            }

            if (depth == 0)
            {
                yield return i;
            }

            if (c is '(' or '[' or '{' or '<')
            {
                depth++;
            }
            else if (c is '"' or '\'' or '`')
            {
                quote = c;
            }
        }
    }
}
