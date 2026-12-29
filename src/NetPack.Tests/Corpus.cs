namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Xunit;

/// <summary>
/// Real packages and applications, see the folder <c>corpus</c>. The packages are not a part
/// of the repository but installed by <c>corpus.sh</c>. Without them the tests are reported
/// as skipped. In CI they must not be, for which <c>NETPACK_CORPUS_REQUIRED</c> is set.
/// </summary>
internal static class Corpus
{
    public static string Root { get; } = Path.GetFullPath(Path.Combine(GetSourceFolder(), "..", "..", "corpus"));

    public static string NodeModules => Path.Combine(Root, "node_modules");

    /// <summary>The ones of an application that has its own.</summary>
    public static string GetNodeModules(string application) => Path.Combine(Root, application, "node_modules");

    /// <summary>What <c>corpus.sh</c> writes once it is done.</summary>
    public static bool IsInstalled { get; } = new[] { "", "pnpm", "svelte4", "angular" }.All(m => File.Exists(Path.Combine(Root, m, "node_modules", ".corpus")));

    public static bool IsRequired => Environment.GetEnvironmentVariable("NETPACK_CORPUS_REQUIRED") is not (null or "" or "0");

    /// <summary>The reason to skip a test, or null if there is none.</summary>
    public static string? Skip => IsInstalled || IsRequired ? null : "The packages are not installed, run ./corpus.sh";

    private static string GetSourceFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}

/// <summary>A test that needs the <see cref="Corpus"/>.</summary>
public sealed class CorpusFactAttribute : FactAttribute
{
    public CorpusFactAttribute() => Skip = Corpus.Skip;
}

/// <summary>A test that needs the <see cref="Corpus"/>.</summary>
public sealed class CorpusTheoryAttribute : TheoryAttribute
{
    public CorpusTheoryAttribute() => Skip = Corpus.Skip;
}
