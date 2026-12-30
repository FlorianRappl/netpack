namespace NetPack;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Graph.Bundles;
using NetPack.Graph.Writers;

/// <summary>
/// Options for a bundle run. These mirror the CLI flags; every property has a
/// sensible default, so <c>new BundleOptions()</c> is a valid production-ESM build.
/// </summary>
public sealed record BundleOptions
{
    /// <summary>Optimize output for size (minify JS/CSS/HTML, tree-shake).</summary>
    public bool Minify { get; init; }

    /// <summary>Whether there is a source map for each JavaScript bundle, and where
    /// (<c>--sourcemap</c>). By default there is none.</summary>
    public SourceMapMode SourceMaps { get; init; }

    /// <summary>Put the original code in the source maps (<c>--sources-content</c>).
    /// Defaults to <c>true</c>.</summary>
    public bool SourcesContent { get; init; } = true;

    /// <summary>The output module format for JS bundles (default ESM).</summary>
    public ModuleFormat Format { get; init; } = ModuleFormat.Esm;

    /// <summary>The global variable for the exports of the entry point of a UMD bundle
    /// (<c>--global-name</c>), e.g. <c>MyLib</c> or <c>Acme.MyLib</c>. By default it is
    /// derived from the name of the file.</summary>
    public string GlobalName { get; init; } = "";

    /// <summary>The global variables in which a UMD bundle finds its externals
    /// (<c>--globals</c>), e.g. <c>React</c> for <c>react</c>.</summary>
    public IReadOnlyDictionary<string, string>? Globals { get; init; }

    /// <summary>The target runtime (default web).</summary>
    public Platform Platform { get; init; } = Platform.Web;

    /// <summary>Naming template for emitted bundles (<c>[name]</c>/<c>[hash]</c>).</summary>
    public string EntryNames { get; init; } = "[name]";

    /// <summary>Base path/URL prepended to references to emitted files.</summary>
    public string PublicPath { get; init; } = "";

    /// <summary>Text placed on top of each entry JS bundle, followed by a newline
    /// (<c>--banner</c>). Empty by default; shared split chunks do not receive it.</summary>
    public string Banner { get; init; } = "";

    /// <summary>How third-party licenses are handled (<c>--licenses</c>). Defaults
    /// to <see cref="LicenseMode.Skip"/>.</summary>
    public LicenseMode Licenses { get; init; } = LicenseMode.Skip;

    /// <summary>How imported CSS is referenced (<c>--css</c>). Defaults to
    /// <see cref="CssMode.Auto"/>, where each module applies the styles it imports.</summary>
    public CssMode Css { get; init; } = CssMode.Auto;

    /// <summary>Import specifiers to keep external (not bundled).</summary>
    public IEnumerable<string> Externals { get; init; } = [];

    /// <summary>Dependencies emitted as shared bundles + import-map entries.</summary>
    public IEnumerable<string> Shared { get; init; } = [];

    /// <summary>Compile-time constant substitutions (<c>--define</c>).</summary>
    public IReadOnlyDictionary<string, string>? Define { get; init; }

    /// <summary>Import-specifier rewrites (<c>--alias</c>).</summary>
    public IReadOnlyDictionary<string, string>? Alias { get; init; }

    /// <summary>Global variables that come from a module (<c>--provide</c>), e.g.
    /// <c>Buffer</c> from <c>buffer#Buffer</c>.</summary>
    public IReadOnlyDictionary<string, string>? Provide { get; init; }

    /// <summary>What to leave out of the output (<c>--drop</c>), e.g. the calls of
    /// <c>console</c>. By default nothing.</summary>
    public DropKinds Drop { get; init; }

    /// <summary>Compile Solid components in a way that the page can take over what was
    /// rendered on the server (<c>--hydratable</c>). Required for both builds.</summary>
    public bool Hydratable { get; init; }

    /// <summary>What to do differently for some of the frameworks (<c>--frameworks</c>), e.g.
    /// <c>["angular"] = FrameworkConfig.Off</c>. By default netpack recognizes them.</summary>
    public IReadOnlyDictionary<string, Config.FrameworkConfig>? Frameworks { get; init; }

    /// <summary>Per-extension loader overrides (<c>--loader</c>).</summary>
    public IReadOnlyDictionary<string, string>? Loader { get; init; }

    /// <summary>What the output has to run in (<c>--target</c>), e.g. <c>es2020</c> or
    /// <c>chrome100</c>. By default the syntax stays as it is.</summary>
    /// <seealso cref="SyntaxTarget.Parse"/>
    public IEnumerable<string>? Target { get; init; }

    /// <summary>Extra <c>package.json</c> <c>exports</c> conditions.</summary>
    public IEnumerable<string>? Conditions { get; init; }

    /// <summary>Keep every bare (node_modules) import external.</summary>
    public bool ExternalPackages { get; init; }

    /// <summary>Maximum size in bytes for assets inlined as data URIs
    /// (<c>--inline-limit</c>). 0 (default) disables inlining.</summary>
    public int InlineLimit { get; init; }

    /// <summary>Split-chunks configuration for custom chunk grouping strategies.</summary>
    public Config.SplitChunksConfig? SplitChunks { get; init; }

    /// <summary>
    /// When set, emits a build metafile JSON (esbuild-compatible) to the given
    /// path after bundling. The manifest contains inputs, outputs, byte sizes,
    /// dependency edges, and entry-point information for tooling and analysis.
    /// Null (the default) means no metafile is produced.
    /// </summary>
    public string? MetafilePath { get; init; }
}

/// <summary>The result of a bundle: emitted-file metadata plus each file's bytes.</summary>
public sealed record BundleResult(IReadOnlyList<EmittedFile> Files, IReadOnlyDictionary<string, byte[]> Outputs)
{
    /// <summary>What was wrong with the project, both errors and warnings.</summary>
    public IReadOnlyList<BuildMessage> Messages { get; init; } = [];

    /// <summary>False if there was an error, in which case the outputs are incomplete.</summary>
    public bool Success => Messages.All(m => m.Severity != Syntax.DiagnosticSeverity.Error);
}

/// <summary>
/// The public entry point for using netpack as a library. Bundles a project
/// starting at an entry file (an <c>.html</c>, <c>.js</c>/<c>.ts</c>,
/// <c>.jsx</c>/<c>.tsx</c>, <c>.css</c>, …) either to memory
/// (<see cref="BundleAsync(string, BundleOptions?)"/>), straight to a directory
/// (<see cref="WriteToDirectoryAsync(string, string, BundleOptions?)"/>), or to a certain file
/// (<see cref="WriteToFileAsync"/>).
/// </summary>
public static class Bundler
{
    private static OutputOptions ToOutputOptions(BundleOptions options, int entries) => new()
    {
        IsOptimizing = options.Minify,
        IsReloading = false,
        SourceMaps = options.SourceMaps,
        SourcesContent = options.SourcesContent,
        Format = options.Format,
        GlobalName = GlobalVariable.Check(options.GlobalName, options.Format, entries),
        Globals = GlobalVariable.Check(options.Globals),
        EntryNames = options.EntryNames,
        PublicPath = options.PublicPath,
        Banner = options.Banner,
        Licenses = options.Licenses,
        InlineLimit = options.InlineLimit,
        MetafilePath = options.MetafilePath,
    };

    private static Task<Traverse> BuildGraph(IReadOnlyList<string> entryPaths, BundleOptions options) => Traverse.From(
        entryPaths.Count > 0 ? entryPaths[0] : throw new System.ArgumentException("There has to be at least one entry point.", nameof(entryPaths)),
        options.Externals, options.Shared, platform: options.Platform,
        defines: options.Define, aliases: options.Alias, loaders: options.Loader,
        conditions: options.Conditions, externalPackages: options.ExternalPackages,
        splitChunks: options.SplitChunks, cssMode: options.Css, target: SyntaxTarget.Parse(options.Target), provide: options.Provide,
        drop: options.Drop,
        isOptimizing: options.Minify,
        otherEntries: entryPaths.Skip(1),
        hydratable: options.Hydratable,
        frameworks: options.Frameworks);

    /// <summary>Bundles the project and returns every emitted file in memory. Check
    /// <see cref="BundleResult.Success"/> before making use of them.</summary>
    public static Task<BundleResult> BundleAsync(string entryPath, BundleOptions? options = null)
        => BundleAsync([entryPath], options);

    /// <summary>Bundles several entry points at once. They share the chunks with the modules
    /// that more than one of them uses. Entry points with the same file name get the name of
    /// their folder, too, e.g. <c>about-index.html</c>.</summary>
    /// <inheritdoc cref="BundleAsync(string, BundleOptions?)"/>
    public static async Task<BundleResult> BundleAsync(IReadOnlyList<string> entryPaths, BundleOptions? options = null)
    {
        options ??= new BundleOptions();
        using var graph = await BuildGraph(entryPaths, options);
        var writer = new MemoryResultWriter(graph.Context);
        var files = await writer.WriteOut(ToOutputOptions(options, entryPaths.Count));
        var outputs = files.ToDictionary(file => file.Name, file => writer.GetFile(file.Name) ?? []);
        return new BundleResult(files, outputs) { Messages = graph.Context.Messages };
    }

    /// <summary>Bundles the project and writes every emitted file to
    /// <paramref name="outputDirectory"/> (created if it does not exist),
    /// returning the emitted-file report.</summary>
    /// <exception cref="BuildFailedException">The project has errors. Nothing is written
    /// then, so whatever was in the directory before stays as it is.</exception>
    public static Task<IReadOnlyList<EmittedFile>> WriteToDirectoryAsync(
        string entryPath, string outputDirectory, BundleOptions? options = null)
        => WriteToDirectoryAsync([entryPath], outputDirectory, options);

    /// <summary>Bundles several entry points at once, see
    /// <see cref="BundleAsync(IReadOnlyList{string}, BundleOptions?)"/>, and writes every
    /// emitted file to <paramref name="outputDirectory"/>.</summary>
    /// <inheritdoc cref="WriteToDirectoryAsync(string, string, BundleOptions?)"/>
    public static Task<IReadOnlyList<EmittedFile>> WriteToDirectoryAsync(
        IReadOnlyList<string> entryPaths, string outputDirectory, BundleOptions? options = null)
        => WriteAsync(entryPaths, outputDirectory, null, options ?? new BundleOptions());

    /// <summary>Bundles the project and writes the result to <paramref name="outputFile"/>.
    /// This is possible for a script or a stylesheet as the entry point. Whatever else there
    /// is, e.g. a source map, chunks, or assets, ends up in the same directory (created if it
    /// does not exist). Returns the emitted-file report.</summary>
    /// <exception cref="BuildFailedException">The project has errors. Nothing is written
    /// then, so whatever was in the directory before stays as it is.</exception>
    public static Task<IReadOnlyList<EmittedFile>> WriteToFileAsync(
        string entryPath, string outputFile, BundleOptions? options = null)
    {
        var (directory, name) = EntryFile.Split(Path.GetFullPath(outputFile));
        return WriteAsync([entryPath], directory, name, options ?? new BundleOptions());
    }

    private static async Task<IReadOnlyList<EmittedFile>> WriteAsync(
        IReadOnlyList<string> entryPaths, string outputDirectory, string? entryFile, BundleOptions options)
    {
        using var graph = await BuildGraph(entryPaths, options);

        if (graph.Context.HasErrors)
        {
            throw new BuildFailedException(graph.Context.Messages);
        }

        if (entryFile is not null)
        {
            EntryFile.Assign(graph.Context, entryFile);
        }

        var outputOpts = ToOutputOptions(options, entryPaths.Count);
        Directory.CreateDirectory(outputDirectory);
        var writer = new DiskResultWriter(graph.Context, outputDirectory);
        var emitted = await writer.WriteOut(outputOpts);

        if (!string.IsNullOrEmpty(outputOpts.MetafilePath))
        {
            var metafilePath = Path.IsPathRooted(outputOpts.MetafilePath)
                ? outputOpts.MetafilePath
                : Path.Combine(Environment.CurrentDirectory, outputOpts.MetafilePath);
            var json = Traverse.BuildMetafile(graph.Context, emitted, inlineLimit: outputOpts.InlineLimit);
            var dir = Path.GetDirectoryName(metafilePath);
            if (dir is not null) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(metafilePath, json);
        }

        return emitted;
    }
}
