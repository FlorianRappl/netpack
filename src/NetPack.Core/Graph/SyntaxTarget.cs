namespace NetPack.Graph;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>Syntax that is newer than ES2018, the oldest language version that is supported.</summary>
[Flags]
internal enum SyntaxFeatures
{
    None = 0,
    OptionalCatchBinding = 1 << 0,
    BigInt = 1 << 1,
    NullishCoalescing = 1 << 2,
    OptionalChaining = 1 << 3,
    NumericSeparators = 1 << 4,
    LogicalAssignment = 1 << 5,
    ClassFields = 1 << 6,
    PrivateMembers = 1 << 7,
    PrivateIn = 1 << 8,
    StaticBlocks = 1 << 9,
    TopLevelAwait = 1 << 10,

    /// <summary>The flag <c>s</c>, named groups and <c>\p{…}</c>, which are part of ES2018 but
    /// came late to some engines.</summary>
    RegExp2018 = 1 << 11,
    RegExpLookbehind = 1 << 12,
    /// <summary>The flag <c>d</c>.</summary>
    RegExpIndices = 1 << 13,
    /// <summary>The flag <c>v</c>.</summary>
    RegExpSets = 1 << 14,
    /// <summary><c>(?i:…)</c></summary>
    RegExpModifiers = 1 << 15,

    /// <summary>U+2028 and U+2029, which were line breaks before.</summary>
    SeparatorsInStrings = 1 << 16,
}

/// <summary>
/// Where the output has to run, as given by <c>--target</c>: language versions and engines,
/// of which all have to understand it. Without any, the syntax stays as it is.
/// </summary>
public sealed class SyntaxTarget
{
    private const int OldestVersion = 2018;
    private const int LatestVersion = 2025;

    /// <summary>For each feature the first version that knows it: the language, then the
    /// engines in the order of <see cref="Engines"/>. Those without any do not know it.</summary>
    private static readonly (SyntaxFeatures Feature, int Version, string?[] Engines)[] Table =
    [
        //                                              chrome  edge    firefox  safari  ios     node     deno
        (SyntaxFeatures.OptionalCatchBinding, 2019,    ["66",   "79",   "58",    "11.1", "11.3", "10",    "1"]),
        (SyntaxFeatures.SeparatorsInStrings, 2019,     ["66",   "79",   "62",    "12",   "12",   "10",    "1"]),
        (SyntaxFeatures.BigInt, 2020,                  ["67",   "79",   "68",    "14",   "14",   "10.4",  "1"]),
        (SyntaxFeatures.NullishCoalescing, 2020,       ["80",   "80",   "72",    "13.1", "13.4", "14",    "1"]),
        // Before, V8 got a spread within an optional call wrong.
        (SyntaxFeatures.OptionalChaining, 2020,        ["91",   "91",   "74",    "13.1", "13.4", "16.1",  "1.9"]),
        (SyntaxFeatures.NumericSeparators, 2021,       ["75",   "79",   "70",    "13",   "13",   "12.5",  "1"]),
        (SyntaxFeatures.LogicalAssignment, 2021,       ["85",   "85",   "79",    "14",   "14",   "15",    "1.2"]),
        (SyntaxFeatures.ClassFields, 2022,             ["73",   "79",   "75",    "14.1", "14.5", "12",    "1"]),
        (SyntaxFeatures.PrivateMembers, 2022,          ["84",   "84",   "90",    "15",   "15",   "14.6",  "1"]),
        (SyntaxFeatures.PrivateIn, 2022,               ["91",   "91",   "90",    "15",   "15",   "16.9",  "1.9"]),
        (SyntaxFeatures.StaticBlocks, 2022,            ["94",   "94",   "93",    "16.4", "16.4", "16.11", "1.14"]),
        (SyntaxFeatures.TopLevelAwait, 2022,           ["89",   "89",   "89",    "15",   "15",   "14.8",  "1"]),
        (SyntaxFeatures.RegExp2018, 2018,              ["64",   "79",   "78",    "11.1", "11.3", "10",    "1"]),
        (SyntaxFeatures.RegExpLookbehind, 2018,        ["62",   "79",   "78",    "16.4", "16.4", "10",    "1"]),
        (SyntaxFeatures.RegExpIndices, 2022,           ["90",   "90",   "88",    "15",   "15",   "16",    "1.8"]),
        (SyntaxFeatures.RegExpSets, 2024,              ["112",  "112",  "116",   "17",   "17",   "20",    "1.32"]),
        (SyntaxFeatures.RegExpModifiers, 2025,         ["125",  "125",  "132",   null,   null,   "23",    "2"]),
    ];

    /// <summary>The engines, along with the first version that knows ES2018.</summary>
    private static readonly (string Name, string Oldest)[] Engines =
    [
        ("chrome", "64"), ("edge", "79"), ("firefox", "57"), ("safari", "12"), ("ios", "12"), ("node", "10"), ("deno", "1"),
    ];

    /// <summary>The latest version of the language.</summary>
    public static SyntaxTarget Latest { get; } = new(SyntaxFeatures.None);

    private SyntaxTarget(SyntaxFeatures missing) => Missing = missing;

    /// <summary>What at least one of the targets does not know.</summary>
    internal SyntaxFeatures Missing { get; }

    /// <summary>Parses targets like <c>es2020</c> or <c>chrome100</c>, each of which can also
    /// be a list that is separated by commas.</summary>
    /// <exception cref="ArgumentException">One of them is unknown or too old.</exception>
    public static SyntaxTarget Parse(IEnumerable<string>? targets)
    {
        var missing = SyntaxFeatures.None;

        foreach (var target in (targets ?? []).SelectMany(m => m.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)))
        {
            missing |= FindMissing(target.ToLowerInvariant());
        }

        return missing == SyntaxFeatures.None ? Latest : new SyntaxTarget(missing);
    }

    private static SyntaxFeatures FindMissing(string target)
    {
        if (target == "esnext")
        {
            return SyntaxFeatures.None;
        }

        var name = target.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '.');
        var text = target[name.Length..];

        if (name == "es" && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year is >= OldestVersion and <= LatestVersion)
        {
            return Combine(Table.Where(m => m.Version > year));
        }

        var index = Array.FindIndex(Engines, m => m.Name == name);

        if (index < 0 || !TryParseVersion(text, out var version))
        {
            throw new ArgumentException($"The target '{target}' is not supported. Use {string.Join(", ", Enumerable.Range(OldestVersion, LatestVersion - OldestVersion + 1).Select(m => $"es{m}"))}, esnext, or an engine with its version, e.g. chrome100. The engines are {string.Join(", ", Engines.Select(m => m.Name))}.");
        }

        if (TryParseVersion(Engines[index].Oldest, out var oldest) && version < oldest)
        {
            throw new ArgumentException($"The target '{target}' is not supported, as it is too old. The oldest one is {name}{Engines[index].Oldest}.");
        }

        return Combine(Table.Where(m => !TryParseVersion(m.Engines[index], out var first) || version < first));
    }

    private static SyntaxFeatures Combine(IEnumerable<(SyntaxFeatures Feature, int, string?[])> features)
        => features.Aggregate(SyntaxFeatures.None, (all, m) => all | m.Feature);

    private static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0);
        return text is { Length: > 0 } && Version.TryParse(text.Contains('.') ? text : $"{text}.0", out version!);
    }
}
