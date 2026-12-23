namespace NetPack.Syntax;

using System.Globalization;
using System.Runtime.CompilerServices;

/// <summary>
/// Character classification helpers used by the tokenizer. The common ASCII
/// ranges are handled with branch-light comparisons; non-ASCII characters fall
/// back to Unicode general categories that approximate the ECMAScript
/// <c>ID_Start</c> / <c>ID_Continue</c> productions.
/// </summary>
internal static class CharUtil
{
    public const char Bom = (char)0xFEFF;
    public const char ZeroWidthNonJoiner = (char)0x200C;
    public const char ZeroWidthJoiner = (char)0x200D;
    public const char LineSeparator = (char)0x2028;
    public const char ParagraphSeparator = (char)0x2029;
    public const char NextLine = (char)0x0085;
    public const char NonBreakingSpace = (char)0x00A0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsLineTerminator(char c)
        => c is '\n' or '\r' or LineSeparator or ParagraphSeparator;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsWhiteSpace(char c)
    {
        switch (c)
        {
            case ' ':
            case '\t':
            case '\v':
            case '\f':
            case NonBreakingSpace:
            case Bom:
                return true;
            default:
                // Other Unicode space separators (rare) — only test non-ASCII.
                return c > 127 && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsDecimalDigit(char c) => c >= '0' && c <= '9';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsHexDigit(char c)
        => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsOctalDigit(char c) => c >= '0' && c <= '7';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsBinaryDigit(char c) => c == '0' || c == '1';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int HexValue(char c)
    {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    }

    /// <summary>True when <paramref name="c"/> may start an identifier.</summary>
    public static bool IsIdentifierStart(char c)
    {
        if (c >= 'a' && c <= 'z') return true;
        if (c >= 'A' && c <= 'Z') return true;
        if (c == '$' || c == '_') return true;
        if (c < 128) return false;
        return IsUnicodeIdentifierStart(c);
    }

    /// <summary>True when <paramref name="c"/> may continue an identifier.</summary>
    public static bool IsIdentifierPart(char c)
    {
        if (c >= 'a' && c <= 'z') return true;
        if (c >= 'A' && c <= 'Z') return true;
        if (c >= '0' && c <= '9') return true;
        if (c == '$' || c == '_') return true;
        if (c < 128) return false;
        if (c == ZeroWidthNonJoiner || c == ZeroWidthJoiner) return true;
        return IsUnicodeIdentifierPart(c);
    }

    /// <summary>True when <paramref name="name"/> can be written as it is where a property
    /// is named, i.e. in <c>a.name</c> or <c>{ name: 1 }</c> (which includes keywords).</summary>
    public static bool IsIdentifierName(string name)
    {
        if (name.Length == 0 || !IsIdentifierStart(name[0]))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!IsIdentifierPart(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True when a surrogate pair at <paramref name="index"/> may start an
    /// identifier (letters outside of the basic plane, e.g. mathematical ones).</summary>
    public static bool IsAstralIdentifierStart(string source, int index)
        => IsSurrogatePair(source, index) && IsStartCategory(CharUnicodeInfo.GetUnicodeCategory(source, index));

    /// <summary>True when a surrogate pair at <paramref name="index"/> may continue an identifier.</summary>
    public static bool IsAstralIdentifierPart(string source, int index)
        => IsSurrogatePair(source, index) && IsPartCategory(CharUnicodeInfo.GetUnicodeCategory(source, index));

    private static bool IsSurrogatePair(string source, int index)
        => char.IsHighSurrogate(source[index]) && index + 1 < source.Length && char.IsLowSurrogate(source[index + 1]);

    // Besides the categories, Unicode lists a few characters explicitly
    // (Other_ID_Start / Other_ID_Continue).
    private static bool IsUnicodeIdentifierStart(char c)
        => IsStartCategory(CharUnicodeInfo.GetUnicodeCategory(c))
            || (int)c is 0x1885 or 0x1886 or 0x2118 or 0x212E or 0x309B or 0x309C;

    private static bool IsUnicodeIdentifierPart(char c)
        => IsPartCategory(CharUnicodeInfo.GetUnicodeCategory(c))
            || IsUnicodeIdentifierStart(c)
            || (int)c is 0x00B7 or 0x0387 or (>= 0x1369 and <= 0x1371) or 0x19DA or 0x30FB or 0xFF65;

    private static bool IsStartCategory(UnicodeCategory category)
        => category is UnicodeCategory.UppercaseLetter
            or UnicodeCategory.LowercaseLetter
            or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter
            or UnicodeCategory.OtherLetter
            or UnicodeCategory.LetterNumber;

    private static bool IsPartCategory(UnicodeCategory category)
        => IsStartCategory(category)
            || category is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.DecimalDigitNumber
            or UnicodeCategory.ConnectorPunctuation;
}
