namespace NetPack;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// Brings the arguments into the one form the verb parser gets right. By itself it
/// refuses an option that is given twice (which is what presets with several values as
/// well as the examples in the documentation come down to), takes everything behind a
/// list for a part of it (including the entry point), and cannot turn off what is on by
/// default.
/// </summary>
static class Arguments
{
    /// <summary>The options that take any number of values.</summary>
    internal static readonly HashSet<string> Lists = new(StringComparer.Ordinal)
    {
        "external",
        "shared",
        "define",
        "alias",
        "provide",
        "globals",
        "loader",
        "frameworks",
        "proxy",
        "conditions",
        "target",
        "drop",
    };

    /// <summary>The lists in which each value is a <c>key=value</c> pair.</summary>
    private static readonly HashSet<string> Pairs = new(StringComparer.Ordinal)
    {
        "define",
        "alias",
        "provide",
        "globals",
        "loader",
        "frameworks",
        "proxy",
    };

    /// <summary>The options that go without a value.</summary>
    internal static readonly HashSet<string> Switches = new(StringComparer.Ordinal)
    {
        "minify", "clean", "watch", "clear-screen", "interactive",
        "preload", "no-preload", "audit", "no-audit", "sources-content", "no-sources-content",
        "hydratable",
    };

    /// <summary>The switches that are on by default, i.e. have a <c>--no-…</c> form.</summary>
    internal static readonly HashSet<string> Defaults = new(StringComparer.Ordinal)
    {
        "preload", "audit", "sources-content",
    };

    /// <summary>The options that can be used like a switch, but also accept one of a few
    /// values. Anything else that follows does not belong to them.</summary>
    internal static readonly Dictionary<string, string[]> Modes = new(StringComparer.Ordinal)
    {
        ["sourcemap"] = ["true", "false", "linked", "inline", "external", "none"],
    };

    /// <summary>The commands that work with a single file (or folder).</summary>
    private static readonly HashSet<string> Single = new(StringComparer.Ordinal)
    {
        "graph", "inspect", "preview",
    };

    /// <summary>Tells whether there is an entry point among the arguments.</summary>
    public static bool HasEntry(string[] args) => Normalize(args) is [_, var first, ..] && !IsOption(first);

    /// <exception cref="InvalidOperationException">There are more files than the command can
    /// deal with. It would ignore them.</exception>
    public static string[] Normalize(string[] args)
    {
        if (args.Length == 0 || IsOption(args[0]))
        {
            return args;
        }

        var positional = new List<string>();
        var others = new List<string>();
        var lists = new List<(string Name, List<string> Values)>();

        for (var i = 1; i < args.Length; i++)
        {
            if (!IsOption(args[i]))
            {
                positional.Add(args[i]);
                continue;
            }

            var separator = args[i].IndexOf('=');
            var name = separator < 0 ? args[i][2..] : args[i][2..separator];

            if (Lists.Contains(name))
            {
                var values = new List<string>();

                if (separator >= 0)
                {
                    values.Add(args[i][(separator + 1)..]);
                }

                while (HasValue(i) && (!Pairs.Contains(name) || args[i + 1].Contains('=')))
                {
                    values.Add(args[++i]);
                }

                lists.Add((name, values));
            }
            else if (Defaults.Contains(name))
            {
                var value = separator >= 0 ? args[i][(separator + 1)..] : HasValue(i) && bool.TryParse(args[i + 1], out _) ? args[++i] : null;
                others.Add(bool.TryParse(value, out var isOn) && !isOn ? $"--no-{name}" : $"--{name}");
            }
            else if (separator < 0 && Modes.TryGetValue(name, out var modes))
            {
                others.Add($"--{name}={(HasValue(i) && modes.Contains(args[i + 1]) ? args[++i] : modes[0])}");
            }
            else if (separator < 0 && Switches.Contains(name) && HasValue(i) && bool.TryParse(args[i + 1], out var isSet))
            {
                // Not an entry point, although a switch does not need a value.
                i++;

                if (isSet)
                {
                    others.Add($"--{name}");
                }
            }
            else
            {
                others.Add(args[i]);

                if (separator < 0 && !Switches.Contains(name) && HasValue(i))
                {
                    others.Add(args[++i]);
                }
            }
        }

        if (positional.Count == 0)
        {
            // `--external react src/index.html`: nothing but the file system tells where
            // the list ends.
            var values = lists.Select(m => m.Values).FirstOrDefault(m => m.Count > 1 && File.Exists(m[^1]));

            if (values is not null)
            {
                positional.Add(values[^1]);
                values.RemoveAt(values.Count - 1);
            }
        }

        if (positional.Count > 1 && Single.Contains(args[0]))
        {
            throw new InvalidOperationException($"The command '{args[0]}' takes a single path, but got {positional.Count}: {string.Join(", ", positional)}.");
        }

        return [
            args[0],
            .. positional,
            .. others,
            .. lists.GroupBy(m => m.Name).SelectMany(m => m.SelectMany(n => n.Values).Prepend($"--{m.Key}")),
        ];

        bool HasValue(int index) => index + 1 < args.Length && !IsOption(args[index + 1]);
    }

    private static bool IsOption(string arg) => arg.StartsWith("--", StringComparison.Ordinal);
}
