namespace NetPack.Graph.Astro;

using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// The placeholder for the URL of a file. The pages of a site are rendered before it is known
/// what the files are called in the end, and a URL may be anywhere: in an attribute, in a
/// list of images, or in the properties of a component. It only has characters that are left
/// alone in all of these.
/// </summary>
internal readonly partial record struct AstroToken(string Path, int? Width = null, int? Height = null, string? Format = null)
{
    [GeneratedRegex("/__netpack_([0-9a-f]+)__")]
    private static partial Regex Pattern();

    public override string ToString()
    {
        var text = string.Join('\n', Path, Width?.ToString(CultureInfo.InvariantCulture), Height?.ToString(CultureInfo.InvariantCulture), Format);
        return $"/__netpack_{Convert.ToHexString(Encoding.UTF8.GetBytes(text)).ToLowerInvariant()}__";
    }

    public static bool TryParse(string text, out AstroToken token)
    {
        var match = Pattern().Match(text);
        token = match.Success && match.Length == text.Length ? Decode(match) : default;
        return token.Path is not null;
    }

    /// <summary>Puts something else in place of all tokens.</summary>
    public static string Replace(string text, Func<AstroToken, string> replace) => Pattern().Replace(text, m => replace(Decode(m)));

    /// <summary>Lists the different tokens in the order of their first use.</summary>
    public static IEnumerable<AstroToken> Find(string text) => Pattern().Matches(text).Select(Decode).Distinct();

    private static AstroToken Decode(Match match)
    {
        var parts = Encoding.UTF8.GetString(Convert.FromHexString(match.Groups[1].ValueSpan)).Split('\n');
        return new AstroToken(parts[0], Read(parts[1]), Read(parts[2]), parts[3].Length > 0 ? parts[3] : null);

        static int? Read(string value) => value.Length > 0 ? int.Parse(value, CultureInfo.InvariantCulture) : null;
    }
}
