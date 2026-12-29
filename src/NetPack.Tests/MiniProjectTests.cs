namespace NetPack.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Config;
using NetPack.Graph;
using NetPack.Syntax;
using Xunit;

/// <summary>
/// Runs the small projects from the <c>Projects</c> folder as they are and once more for
/// each kind of output. All of them have to print the same, i.e. it is Node that decides
/// what is right.
///
/// A file contains any number of projects in the form
/// <code>
/// ##### name [cjs] [only=kind,kind] [skip=kind,kind]
/// === main.js
/// console.log("the first file is the entry point");
/// === expected
/// what to print, for the few cases in which the original does not run natively
/// </code>
/// where <c>cjs</c> says that its <c>.js</c> files are CommonJS modules. A kind also stands
/// for those derived from it (<c>esm</c> for <c>esm-min</c>) unless it ends with <c>!</c>.
/// </summary>
public class MiniProjectTests(MiniProjectFixture fixture) : IClassFixture<MiniProjectFixture>
{
    public static TheoryData<string, string> Runs()
    {
        var data = new TheoryData<string, string>();

        foreach (var project in MiniProject.LoadAll())
        {
            foreach (var kind in project.Kinds)
            {
                data.Add(project.Name, kind);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public void Prints_the_same_as_the_original(string project, string kind)
    {
        var (expected, actual) = fixture.GetResult(project, kind);
        Assert.Equal(expected, actual);
    }
}

internal sealed record MiniProject(string Name, bool IsCommonJs, IReadOnlyList<(string Name, string Content)> Files, IReadOnlyList<string> Kinds)
{
    /// <summary>What is changed compared to the defaults, by the name of the kind.</summary>
    public static readonly IReadOnlyDictionary<string, BundleOptions> AllKinds = new Dictionary<string, BundleOptions>
    {
        ["esm"] = new() { Platform = Platform.Node },
        ["esm-min"] = new() { Platform = Platform.Node, Minify = true },
        ["esm-map"] = new() { Platform = Platform.Node, SourceMaps = SourceMapMode.Linked },
        ["esm-hash"] = new() { Platform = Platform.Node, Minify = true, EntryNames = "[name]-[hash]" },
        ["esm-split"] = new() { Platform = Platform.Node, SplitChunks = new SplitChunksConfig { Chunks = "all", MinSize = 0 } },
        ["cjs"] = new() { Platform = Platform.Node, Format = ModuleFormat.CommonJs, PublicPath = "https://cdn.example.com/app" },
        ["cjs-min"] = new() { Platform = Platform.Node, Format = ModuleFormat.CommonJs, Minify = true },
        ["umd"] = new() { Platform = Platform.Node, Format = ModuleFormat.Umd },
        ["umd-min"] = new() { Platform = Platform.Node, Format = ModuleFormat.Umd, Minify = true },
        ["system"] = new() { Platform = Platform.Node, Format = ModuleFormat.SystemJs },
        ["system-min"] = new() { Platform = Platform.Node, Format = ModuleFormat.SystemJs, Minify = true },
    };

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "Projects");

    public static IEnumerable<MiniProject> LoadAll()
        => Directory.GetFiles(Folder, "*.txt").Order(StringComparer.Ordinal).SelectMany(Load);

    private static IEnumerable<MiniProject> Load(string fileName)
    {
        var content = File.ReadAllText(fileName).ReplaceLineEndings("\n");
        var group = Path.GetFileNameWithoutExtension(fileName);

        foreach (var part in $"\n{content}".Split("\n##### ").Skip(1))
        {
            var sections = part.Split("\n=== ");
            var head = sections[0].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var files = sections.Skip(1).Select(m => m.Split('\n', 2)).Select(m => (m[0].Trim(), m.ElementAtOrDefault(1) ?? "")).ToList();
            var only = GetKinds(head, "only=");
            var skip = GetKinds(head, "skip=");
            var kinds = AllKinds.Keys.Where(m => (only.Count == 0 || Matches(only, m)) && !Matches(skip, m)).ToList();
            yield return new MiniProject($"{group}/{head[0]}", head.Contains("cjs"), files, kinds);
        }
    }

    private static List<string> GetKinds(string[] head, string prefix)
        => head.Where(m => m.StartsWith(prefix, StringComparison.Ordinal)).SelectMany(m => m[prefix.Length..].Split(',')).ToList();

    private static bool Matches(List<string> kinds, string kind)
        => kinds.Any(m => kind == m.TrimEnd('!') || (!m.EndsWith('!') && kind.StartsWith($"{m}-", StringComparison.Ordinal)));
}

/// <summary>Processes all projects at once, as it is mostly waiting for Node.</summary>
public sealed class MiniProjectFixture : IAsyncLifetime
{
    private readonly ConcurrentDictionary<(string Project, string Kind), (string? Expected, string? Actual)> _results = new();
    private readonly string _root = Directory.CreateTempSubdirectory("netpack-projects-").FullName;

    public (string? Expected, string? Actual) GetResult(string project, string kind) => _results[(project, kind)];

    public Task InitializeAsync()
        => Parallel.ForEachAsync(MiniProject.LoadAll(), async (project, _) => await Process(project));

    public Task DisposeAsync()
    {
        Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    private async Task Process(MiniProject project)
    {
        var source = Path.Combine(_root, project.Name, "src");
        var entry = Path.Combine(source, project.Files[0].Name);

        foreach (var (name, content) in project.Files)
        {
            var path = Path.Combine(source, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content);
        }

        if (!project.Files.Any(m => m.Name == "package.json"))
        {
            await WritePackage(source, !project.IsCommonJs);
        }

        var expected = project.Files.FirstOrDefault(m => m.Name == "expected").Content?.Trim() ?? await NodeProcess.RunAsync(entry);

        if (expected is null)
        {
            foreach (var kind in project.Kinds)
            {
                _results[(project.Name, kind)] = (null, null);
            }

            return;
        }

        await Task.WhenAll(project.Kinds.Select(async kind =>
        {
            try
            {
                _results[(project.Name, kind)] = (expected, await Bundle(project, entry, kind));
            }
            catch (Exception exception)
            {
                _results[(project.Name, kind)] = (expected, exception.ToString());
            }
        }));
    }

    private async Task<string?> Bundle(MiniProject project, string entry, string kind)
    {
        var target = Path.Combine(_root, project.Name, kind);
        Directory.CreateDirectory(target);
        await Bundler.WriteToDirectoryAsync(entry, target, MiniProject.AllKinds[kind]);
        await WritePackage(target, kind.StartsWith("esm", StringComparison.Ordinal));

        foreach (var file in Directory.GetFiles(target, "*.js"))
        {
            var source = await File.ReadAllTextAsync(file);
            var module = Parser.ParseModule(source, file, new ParserOptions { Tolerant = true, Jsx = false, TypeScript = false });

            if (module.Diagnostics.Count > 0)
            {
                return $"{Path.GetFileName(file)} is invalid\n{module.Diagnostics[0].FormatWithSource(source, file)}";
            }
        }

        var name = Path.GetFileNameWithoutExtension(entry);
        // The hash comes last, i.e. `main-2-…` is a different file with the same name.
        var output = Directory.GetFiles(target, $"{name}*.js").OrderBy(m => m.Length).First();
        return kind.StartsWith("system", StringComparison.Ordinal)
            ? await NodeProcess.RunAsync(Path.Combine(MiniProject.Folder, "system-loader.cjs"), output)
            : await NodeProcess.RunAsync(output);
    }

    private static Task WritePackage(string folder, bool isModule)
        => File.WriteAllTextAsync(Path.Combine(folder, "package.json"), isModule ? """{"type":"module"}""" : "{}");
}
