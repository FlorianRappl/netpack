namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NetPack;
using NetPack.Syntax;
using Xunit;

/// <summary>
/// A project in a folder of its own, which is written to disk, bundled the way a user
/// does it, and looked at from the outside, i.e. by what ends up in the output folder.
/// </summary>
internal sealed class TestProject : IDisposable
{
    private int _outputs;

    public TestProject(params (string Name, string Content)[] files)
    {
        Root = Directory.CreateTempSubdirectory("netpack-test-").FullName;
        Write("src/package.json", "{}");

        foreach (var (name, content) in files)
        {
            Write($"src/{name}", content);
        }
    }

    public string Root { get; }

    public string Source => System.IO.Path.Combine(Root, "src");

    /// <summary>The folder with the result of the latest build.</summary>
    public string Output { get; private set; } = "";

    /// <summary>The path as netpack knows it, i.e. with the slashes of the system.</summary>
    public string PathOf(string name) => System.IO.Path.GetFullPath(name, Source);

    public void Edit(string name, string content) => Write($"src/{name}", content);

    /// <summary>Makes packages available that are installed somewhere else, see
    /// <see cref="Corpus"/>.</summary>
    public TestProject WithPackages(string nodeModules)
    {
        Directory.CreateSymbolicLink(System.IO.Path.Combine(Source, "node_modules"), nodeModules);
        return this;
    }

    private void Write(string name, string content)
    {
        var path = System.IO.Path.Combine(Root, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>Bundles everything that is reachable from the entry point. The result has
    /// the content of each emitted file by its name.</summary>
    public async Task<IReadOnlyDictionary<string, string>> Bundle(string entry, BundleOptions? options = null)
    {
        Output = System.IO.Path.Combine(Root, $"dist{_outputs++}");
        Directory.CreateDirectory(Output);
        await Bundler.WriteToDirectoryAsync(PathOf(entry), Output, options);
        var result = ReadAll(Output);

        foreach (var (name, content) in result)
        {
            if (name.EndsWith(".js", StringComparison.Ordinal))
            {
                Assert.Empty(Parser.ParseModule(content, name, new ParserOptions { Tolerant = true, Jsx = false, TypeScript = false }).Diagnostics);
            }
        }

        return result;
    }

    /// <summary>Runs a script within the output folder. Null if there is no Node.</summary>
    public async Task<string?> Run(string script)
    {
        await File.WriteAllTextAsync(System.IO.Path.Combine(Output, "package.json"), """{"type":"module"}""");
        var path = System.IO.Path.Combine(Output, "__run.js");
        await File.WriteAllTextAsync(path, script);
        return await NodeProcess.RunAsync(path);
    }

    public static IReadOnlyDictionary<string, string> ReadAll(string directory)
        => Directory.GetFiles(directory, "*", SearchOption.AllDirectories).ToDictionary(
            m => System.IO.Path.GetRelativePath(directory, m).Replace('\\', '/'),
            m => File.ReadAllText(m, Encoding.UTF8),
            StringComparer.Ordinal);

    public void Dispose()
    {
        for (var i = 0; ; i++)
        {
            try
            {
                Directory.Delete(Root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && OperatingSystem.IsWindows() && i < 50)
            {
                // Nobody can delete the working directory of a process, e.g. of the Node that
                // compiled a stylesheet, and it takes a moment until that is gone.
                Thread.Sleep(100);
            }
        }
    }
}
