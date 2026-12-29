namespace NetPack.Graph.Bundles;

using System;
using System.Collections.Generic;
using System.Linq;
using NetPack.Syntax;

/// <summary>
/// The name of a global variable, or of something within one such as <c>Acme.MyLib</c>.
/// </summary>
internal static class GlobalVariable
{
    /// <summary>Makes sure that a name is one, so that a mistake is noticed before there is
    /// any output.</summary>
    public static string Check(string name)
        => name.Length == 0 || Split(name).All(CharUtil.IsIdentifierName)
            ? name
            : throw new InvalidOperationException($"Invalid name of a global variable '{name}'. Expected something like MyLib or Acme.MyLib.");

    /// <summary>Also makes sure that the name is not used for several entry points, as each
    /// of them would replace what the one before has provided. Only a UMD bundle uses it at
    /// all.</summary>
    public static string Check(string name, ModuleFormat format, int entries)
        => Check(name).Length == 0 || format != ModuleFormat.Umd || entries == 1
            ? name
            : throw new InvalidOperationException($"The global variable '{name}' is only possible for a single entry point, but got {entries}. Without a name each of them uses the one of its file.");

    public static IReadOnlyDictionary<string, string>? Check(IReadOnlyDictionary<string, string>? globals)
    {
        foreach (var (specifier, name) in globals ?? new Dictionary<string, string>())
        {
            if (Check(name).Length == 0)
            {
                throw new InvalidOperationException($"The name of the global variable for '{specifier}' is missing.");
            }
        }

        return globals;
    }

    public static string[] Split(string name) => name.Split('.');
}
