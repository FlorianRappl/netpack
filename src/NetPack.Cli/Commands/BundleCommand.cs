namespace NetPack.Commands;

using System.Diagnostics;
using System.Runtime;
using CommandLine;
using NetPack.Graph;
using NetPack.Graph.Bundles;
using NetPack.Graph.Writers;
using NetPack.Plugins;
using NetPack.Server;

[Verb("bundle", HelpText = "Bundles the code starting at the given entry point.")]
public class BundleCommand : ICommand
{
    private readonly DirectoryListingCache _resolutionCache = new();

    // Shared across variant runs so multi-target builds (via presets) reuse the parse cache.
    private static readonly BuildCache _buildCache = new();
    private static readonly CodegenCache _codegenCache = new();
    private static readonly RenderCache _renderCache = new();
    private static readonly PassContext _passContext = new();
    private static readonly ModuleIdMap _moduleIds = new();

    [Value(0, HelpText = "The entry point files where the bundler should start.")]
    public IEnumerable<string> FilePaths { get; set; } = [];

    [Option("outdir", HelpText = "(Default: dist) The directory where the generated files should be placed.")]
    public string? OutDir { get; set; }

    [Option("outfile", HelpText = "The file for the bundle of a script or stylesheet, instead of --outdir. Everything else is placed next to it.")]
    public string? OutFile { get; set; }

    [Option("minify", Default = false, HelpText = "Indicates if the generated files should be optimized for file size.")]
    public bool Minify { get; set; } = false;

    [Option("sourcemap", Default = "false", HelpText = "Emit a source map for each JavaScript bundle: linked (a .js.map next to it, the default without a value), inline (within the bundle), or external (a .js.map that is not mentioned in the bundle).")]
    public string SourceMap { get; set; } = "false";

    [Option("sources-content", Default = true, HelpText = "Include the original code in the source maps (use --sources-content=false to leave it out).")]
    public bool SourcesContent { get; set; } = true;

    [Option("no-sources-content", HelpText = "Do not include the original code in the source maps.")]
    public bool NoSourcesContent { get; set; } = false;

    [Option("clean", Default = false, HelpText = "Indicates if the output directory should be cleaned first.")]
    public bool Clean { get; set; } = false;

    [Option("external", HelpText = "Indicates if an import should be treated as an external.")]
    public IEnumerable<string> Externals { get; set; } = [];

    [Option("shared", HelpText = "Indicates if a dependency should be shared.")]
    public IEnumerable<string> Shared { get; set; } = [];

    [Option("format", Default = "esm", HelpText = "The output module format (esm, cjs, umd, systemjs).")]
    public string Format { get; set; } = "esm";

    [Option("global-name", Default = "", HelpText = "The global variable for the exports of a UMD bundle, e.g. MyLib or Acme.MyLib. Derived from the file name by default.")]
    public string GlobalName { get; set; } = "";

    [Option("globals", HelpText = "The global variable in which a UMD bundle finds an external, e.g. --globals react=React.")]
    public IEnumerable<string> Globals { get; set; } = [];

    [Option("platform", Default = "web", HelpText = "The target runtime (web, node, deno). Decides which modules stay external as runtime built-ins.")]
    public string Platform { get; set; } = "web";

    [Option("define", HelpText = "Replace a global identifier with a constant expression, e.g. --define process.env.NODE_ENV=\"production\".")]
    public IEnumerable<string> Define { get; set; } = [];

    [Option("alias", HelpText = "Rewrite an import specifier, e.g. --alias react=preact/compat or --alias @=./src.")]
    public IEnumerable<string> Alias { get; set; } = [];

    [Option("provide", HelpText = "Take a global variable from a module where it is used, e.g. --provide Buffer=buffer#Buffer.")]
    public IEnumerable<string> Provide { get; set; } = [];

    [Option("hydratable", Default = false, HelpText = "Compile Solid components in a way that the page can take over what was rendered on the server. Required for both builds.")]
    public bool Hydratable { get; set; } = false;

    [Option("frameworks", HelpText = "Change what belongs to a framework (angular, astro, solid, svelte, vue): --frameworks angular=false turns it off, --frameworks solid=src/solid/ limits it to some files (only solid).")]
    public IEnumerable<string> Frameworks { get; set; } = [];

    [Option("drop", HelpText = "Leave something out of the output: console (all calls of console.*, including their arguments) and debugger (all such statements).")]
    public IEnumerable<string> Drop { get; set; } = [];

    [Option("loader", HelpText = "Override how a file extension is handled, e.g. --loader .svg=text (js, jsx, ts, tsx, json, css, text, base64, dataurl, file, copy, empty).")]
    public IEnumerable<string> Loader { get; set; } = [];

    [Option("entry-names", Default = "[name]", HelpText = "Naming template for emitted bundles with [name]/[hash] placeholders, e.g. [name]-[hash] for cache-busting.")]
    public string EntryNames { get; set; } = "[name]";

    [Option("public-path", Default = "", HelpText = "Base path/URL prepended to references to emitted files, e.g. https://cdn.example.com/app or /static.")]
    public string PublicPath { get; set; } = "";

    [Option("banner", Default = "", HelpText = "Text placed on top of the entry JS bundle, followed by a newline, e.g. --banner \"// (c) 2026 Acme\". Empty by default.")]
    public string Banner { get; set; } = "";

    [Option("target", HelpText = "What the output has to run in, e.g. es2020 or chrome100,safari15. Newer syntax is replaced; missing functions are not added. Default: esnext, i.e. no change.")]
    public IEnumerable<string> Target { get; set; } = [];

    [Option("licenses", Default = "skip", HelpText = "Third-party license handling: skip (default), preamble (keep legal comments in each bundle head), json (write licenses.json), or spdx (write licenses.spdx).")]
    public string Licenses { get; set; } = "skip";

    [Option("css", Default = "auto", HelpText = "How imported CSS is referenced: auto (default), link, style, none, or export.")]
    public string Css { get; set; } = "auto";

    [Option("conditions", HelpText = "Extra package.json 'exports' conditions to honour, on top of the platform defaults (e.g. --conditions development).")]
    public IEnumerable<string> Conditions { get; set; } = [];

    [Option("packages", Default = "bundle", HelpText = "Set to 'external' to keep every node_modules import external instead of bundling it.")]
    public string Packages { get; set; } = "bundle";

    [Option("watch", Default = false, HelpText = "Rebuild and write to the output directory whenever a source file changes (no dev server).")]
    public bool Watch { get; set; } = false;

    [Option("watch-delay", Default = 200, HelpText = "Debounce delay in milliseconds for watch mode (default 200).")]
    public int WatchDelay { get; set; } = 200;

    [Option("clear-screen", Default = false, HelpText = "Clear the terminal on rebuild.")]
    public bool ClearScreen { get; set; } = false;

    [Option("preload", Default = true, HelpText = "Emit <link rel=\"modulepreload\"> for shared JS bundles (use --no-preload to disable).")]
    public bool Preload { get; set; } = true;

    [Option("no-preload", HelpText = "Do not emit <link rel=\"modulepreload\">.")]
    public bool NoPreload { get; set; } = false;

    [Option("inline-limit", Default = 0, HelpText = "Maximum size in bytes to inline assets as data URIs instead of emitting files (0 = disabled).")]
    public int InlineLimit { get; set; } = 0;

    [Option("split-chunks", HelpText = "splitChunks configuration as JSON, e.g. --split-chunks '{\"cacheGroups\":{\"vendors\":{\"test\":\"**/node_modules/**\",\"name\":\"vendors\"}}}'.")]
    public string? SplitChunksJson { get; set; }

    private bool _isCleaned;

    private static bool ParsePackages(string packages) => packages.ToLowerInvariant() switch
    {
        "external" => true,
        "bundle" or "" => false,
        _ => throw new InvalidOperationException($"Unknown --packages '{packages}'. Available: bundle, external."),
    };

    internal static SyntaxTarget ParseTarget(IEnumerable<string> targets)
    {
        try
        {
            return SyntaxTarget.Parse(targets);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(ex.Message);
        }
    }

    /// <summary>Parses repeated <c>key=value</c> option entries (split on the
    /// first <c>=</c>) into a dictionary; later entries win on duplicate keys.</summary>
    internal static IReadOnlyDictionary<string, string> ParseKeyValues(IEnumerable<string> entries, string optionName)
    {
        var map = new Dictionary<string, string>();

        foreach (var entry in entries)
        {
            var index = entry.IndexOf('=');

            if (index <= 0)
            {
                throw new InvalidOperationException($"Invalid --{optionName} '{entry}'. Expected key=value.");
            }

            map[entry[..index]] = entry[(index + 1)..];
        }

        return map;
    }

    /// <summary>Parses entries such as <c>angular=false</c> and <c>solid=src/solid/</c>. The
    /// files for the same framework add up.</summary>
    internal static IReadOnlyDictionary<string, NetPack.Config.FrameworkConfig> ParseFrameworks(IEnumerable<string> entries)
    {
        var map = new Dictionary<string, NetPack.Config.FrameworkConfig>();

        foreach (var entry in entries)
        {
            var index = entry.IndexOf('=');
            var value = entry[(index + 1)..];

            if (index <= 0 || value is "" or "true")
            {
                throw new InvalidOperationException($"Invalid --frameworks '{entry}'. Expected <name>=false or solid=<path>.");
            }

            var name = entry[..index];
            map[name] = value == "false"
                ? NetPack.Config.FrameworkConfig.Off
                : NetPack.Config.FrameworkConfig.For([.. map.GetValueOrDefault(name)?.Include ?? [], value]);
        }

        return map;
    }

    internal static DropKinds ParseDrop(IEnumerable<string> values)
    {
        var kinds = DropKinds.None;

        foreach (var value in values.SelectMany(m => m.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            kinds |= value.ToLowerInvariant() switch
            {
                "console" => DropKinds.Console,
                "debugger" => DropKinds.Debugger,
                _ => throw new InvalidOperationException($"Unknown --drop '{value}'. Available: console, debugger."),
            };
        }

        return kinds;
    }
    internal static SourceMapMode ParseSourceMap(string value) => value.ToLowerInvariant() switch
    {
        "false" or "none" => SourceMapMode.None,
        "true" or "linked" or "" => SourceMapMode.Linked,
        "inline" => SourceMapMode.Inline,
        "external" => SourceMapMode.External,
        _ => throw new InvalidOperationException($"Unknown --sourcemap '{value}'. Available: linked, inline, external, none."),
    };

    internal static LicenseMode ParseLicenses(string value) => value.ToLowerInvariant() switch
    {
        "skip" or "none" or "" => LicenseMode.Skip,
        "preamble" => LicenseMode.Preamble,
        "json" => LicenseMode.Json,
        "spdx" => LicenseMode.Spdx,
        _ => throw new InvalidOperationException($"Unknown --licenses '{value}'. Available: skip, preamble, json, spdx."),
    };

    /// <summary>Provides the absolute paths of the entry points, at least one.</summary>
    internal static IReadOnlyList<string> GetEntries(IEnumerable<string> paths)
    {
        var files = paths.Where(m => m.Length > 0).Select(m => Path.Combine(Environment.CurrentDirectory, m)).ToList();
        return files.Count > 0 ? files : throw new InvalidOperationException("You must specify an entry point.");
    }

    internal static CssMode ParseCssMode(string value) => value.ToLowerInvariant() switch
    {
        "auto" or "" => CssMode.Auto,
        "link" => CssMode.Link,
        "style" => CssMode.Style,
        "none" => CssMode.None,
        "export" => CssMode.Export,
        _ => throw new InvalidOperationException($"Unknown --css '{value}'. Available: auto, link, style, none, export."),
    };

    private static ModuleFormat ParseFormat(string format) => format.ToLowerInvariant() switch
    {
        "esm" or "es" or "module" => ModuleFormat.Esm,
        "cjs" or "commonjs" => ModuleFormat.CommonJs,
        "umd" => ModuleFormat.Umd,
        "system" or "systemjs" => ModuleFormat.SystemJs,
        _ => throw new InvalidOperationException($"Unknown output format '{format}'. Available: esm, cjs, umd, systemjs."),
    };

    internal static NetPack.Config.SplitChunksConfig? ParseSplitChunks(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        return System.Text.Json.JsonSerializer.Deserialize(json, NetPack.Config.SplitChunksSourceGenerationContext.Default.SplitChunksConfig);
    }

    private static NetPack.Graph.Platform ParsePlatform(string platform) => platform.ToLowerInvariant() switch
    {
        "web" or "browser" => NetPack.Graph.Platform.Web,
        "node" => NetPack.Graph.Platform.Node,
        "deno" => NetPack.Graph.Platform.Deno,
        _ => throw new InvalidOperationException($"Unknown platform '{platform}'. Available: web, node, deno."),
    };

    // Enough for some thousand modules.
    private const long ReservedMemory = 240L * 1024 * 1024;

    /// <summary>
    /// Asks for the memory of a build at once, and to do without garbage collections until it is
    /// used up. Nearly everything stays in use until the end, so there is little to collect. Even
    /// more important, memory is otherwise requested in tiny portions, for each of which all
    /// threads have to wait. What is not needed only exists on paper.
    /// </summary>
    private static void ReserveMemory()
    {
        try
        {
            if (GCSettings.LatencyMode != GCLatencyMode.NoGCRegion)
            {
                var size = Math.Min(ReservedMemory, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4);
                // By default there is as much again for large objects, which hardly exist (see
                // the LOHThreshold in the project file).
                GC.TryStartNoGCRegion(size, size / 16);
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            // It is only slower without.
            Log.Debug($"[netpack] No memory was reserved: {ex.Message}");
        }
    }

    public async Task Run()
    {
        if (!Watch)
        {
            ReserveMemory();
        }

        var files = GetEntries(FilePaths);

        if (OutDir is not null && OutFile is not null)
        {
            throw new InvalidOperationException("Use either --outdir or --outfile, but not both.");
        }

        if (OutDir is "" || OutFile is "")
        {
            throw new InvalidOperationException(OutFile is null ? "You must specify a non-empty target directory." : "You must specify a non-empty target file.");
        }

        if (OutFile is not null && files.Count > 1)
        {
            throw new InvalidOperationException($"An output file is only possible for a single entry point, but got {files.Count}. Use --outdir instead.");
        }

        var (outdir, entryFile) = OutFile is null
            ? (Path.Combine(Environment.CurrentDirectory, OutDir ?? "dist"), null)
            : EntryFile.Split(Path.Combine(Environment.CurrentDirectory, OutFile));

        var defines = ParseKeyValues(Define, "define");
        var aliases = ParseKeyValues(Alias, "alias");
        var loaders = ParseKeyValues(Loader, "loader");
        var externalPackages = ParsePackages(Packages);

        var options = new OutputOptions
        {
            IsOptimizing = Minify,
            IsReloading = false,
            SourceMaps = ParseSourceMap(SourceMap),
            SourcesContent = SourcesContent && !NoSourcesContent,
            Format = ParseFormat(Format),
            GlobalName = GlobalVariable.Check(GlobalName, ParseFormat(Format), files.Count),
            Globals = GlobalVariable.Check(ParseKeyValues(Globals, "globals")),
            EntryNames = EntryNames,
            PublicPath = PublicPath,
            Banner = Banner,
            Licenses = ParseLicenses(Licenses),
            EnableModulePreload = Preload && !NoPreload,
            InlineLimit = InlineLimit,
        };

        var platform = ParsePlatform(Platform);

        await using var hooks = RunHooks.For(files[0], PresetArgs.Hooks, isWatching: Watch);
        using var interruption = Watch ? new Interruption() : null;

        Task<DiskResultWriter> Build() => hooks.Track(() => BuildOnce(hooks, files, outdir, entryFile, options, defines, aliases, loaders, externalPackages, platform, ParseSplitChunks(SplitChunksJson)));

        var writer = await Build();

        if (interruption is not null)
        {
            if (writer.HasFailed)
            {
                Console.Error.WriteLine("[netpack] Build failed: The project has errors.");
            }

            using var watcher = new FileWatcher<DiskResultWriter>(writer, WatchDelay, invalidateDirectory: _resolutionCache.Invalidate);
            watcher.Install(async () =>
            {
                if (ClearScreen)
                {
                    Console.Clear();
                }

                await hooks.Invalidate();
                return await Build();
            });
            Console.WriteLine();
            Console.WriteLine("[netpack] Watching for changes — press Ctrl+C to stop.");
            await interruption.Requested;
        }
    }

    private async Task<DiskResultWriter> BuildOnce(
        RunHooks hooks, IReadOnlyList<string> files, string outdir, string? entryFile, OutputOptions options,
        IReadOnlyDictionary<string, string> defines, IReadOnlyDictionary<string, string> aliases,
        IReadOnlyDictionary<string, string> loaders, bool externalPackages, NetPack.Graph.Platform platform,
        NetPack.Config.SplitChunksConfig? splitChunks)
    {
        var watch = Stopwatch.StartNew();
        Console.WriteLine("[netpack] Bundling '{0}' ({1}) ...", string.Join("', '", FilePaths), platform.ToString().ToLowerInvariant());
        Log.Debug($"[netpack] options: minify={Minify}, sourcemap={SourceMap}, format={Format}, packages={Packages}, outdir={outdir}");
        using var graph = await Traverse.From(
            files[0], Externals, Shared, platform: platform,
            defines: defines, envVars: EnvLoader.LoadExpressions(Environment.CurrentDirectory), aliases: aliases, loaders: loaders,
            conditions: Conditions, externalPackages: externalPackages, target: ParseTarget(Target),
            moduleIds: Watch ? _moduleIds : null, directoryFiles: Watch ? _resolutionCache : null,
            // Filling these is only worth it if there is going to be another build.
            buildCache: Watch ? _buildCache : null, codegenCache: Watch ? _codegenCache : null,
            renderCache: Watch ? _renderCache : null, passContext: Watch ? _passContext : null,
            splitChunks: splitChunks, hookModules: PresetArgs.Hooks, cssMode: ParseCssMode(Css), isWatching: Watch, provide: ParseKeyValues(Provide, "provide"),
            drop: ParseDrop(Drop),
            isOptimizing: Minify,
            otherEntries: files.Skip(1), hydratable: Hydratable, output: Watch ? null : options, frameworks: ParseFrameworks(Frameworks));
        var result = new DiskResultWriter(graph.Context, outdir);

        if (graph.Context.HasErrors)
        {
            // Nothing is written, so that the output of an earlier build stays usable.
            var error = new BuildFailedException(graph.Context.Messages);

            if (!Watch)
            {
                throw error;
            }

            await hooks.Fail(error);
            return result;
        }

        if (entryFile is not null)
        {
            EntryFile.Assign(graph.Context, entryFile);
        }

        if (Clean && !_isCleaned)
        {
            OutputDirectory.Clean(outdir, files, Environment.CurrentDirectory);
            _isCleaned = true;
        }

        Directory.CreateDirectory(outdir);
        var emitted = await result.WriteOut(options);
        watch.Stop();

        PrintSummary(emitted, OutDir ?? Path.GetRelativePath(Environment.CurrentDirectory, outdir), watch.ElapsedMilliseconds, Minify, options.SourceMaps);
        return result;
    }

    private void PrintSummary(IReadOnlyList<EmittedFile> files, string outDir, long elapsedMs, bool minified, SourceMapMode sourceMaps)
    {
        if (files.Count == 0)
        {
            Console.WriteLine("[netpack] Nothing was emitted.");
            return;
        }

        var nameWidth = Math.Max(files.Max(f => f.Name.Length), "total".Length);
        var totalHuman = SizeFormatter.Human(files.Sum(f => f.Size));
        var sizeWidth = Math.Max(files.Max(f => SizeFormatter.Human(f.Size).Length), totalHuman.Length);

        Console.WriteLine();
        Console.WriteLine("[netpack] Emitted {0} file{1} to '{2}' in {3} ms (minify: {4}, sourcemap: {5}):",
            files.Count, files.Count == 1 ? "" : "s", outDir, elapsedMs,
            minified ? "on" : "off", sourceMaps switch
            {
                SourceMapMode.None => "off",
                SourceMapMode.Linked => "on",
                _ => sourceMaps.ToString().ToLowerInvariant(),
            });
        Console.WriteLine();

        foreach (var f in files)
        {
            var modules = f.IsBundle
                ? $"   {f.Modules} module{(f.Modules == 1 ? "" : "s")}"
                : "";
            Console.WriteLine("  {0}   {1}{2}",
                f.Name.PadRight(nameWidth),
                SizeFormatter.Human(f.Size).PadLeft(sizeWidth),
                modules);
        }

        Console.WriteLine("  {0}   {1}", new string('-', nameWidth), new string('-', sizeWidth));
        Console.WriteLine("  {0}   {1}", "total".PadRight(nameWidth), totalHuman.PadLeft(sizeWidth));
        Console.WriteLine();
    }
}
