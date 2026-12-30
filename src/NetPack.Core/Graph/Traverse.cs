namespace NetPack.Graph;

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Css.Parser;
using AngleSharp.Text;
using NetPack.Fragments;
using NetPack.Graph.Astro;
using NetPack.Graph.Bundles;
using NetPack.Graph.Visitors;
using NetPack.Graph.Writers;
using NetPack.Json;
using NetPack.Syntax;
using NetPack.Syntax.Optimizer;
using static NetPack.Helpers;

public partial class Traverse(string root, FeatureFlags features, ModuleIdMap? moduleIds = null, DirectoryListingCache? directoryFiles = null, BuildCache? buildCache = null) : IDisposable
{
    private readonly BundlerContext _context = new(root, features, moduleIds);
    private readonly BrowsingContext _browser = new(Configuration.Default.WithCss());
    // Lazy<Task<Node>> — not Task<Node> — so the node is built exactly once per key.
    // ConcurrentDictionary.GetOrAdd may run its value factory more than once under
    // contention; wrapping in Lazy guarantees AddNewNodeToBundle (which has side
    // effects: creating the node, bundle and fragment) runs a single time, so two
    // importers of the same module always share one node (a precondition for
    // shared-chunk detection).
    private readonly ConcurrentDictionary<string, Lazy<Task<Node>>> _reserved = [];

    // The bundle in which a JavaScript module was found first.
    private readonly ConcurrentDictionary<string, bool> _publicDirectories = [];
    private readonly DirectoryListingCache _directoryFiles = directoryFiles ?? new();
    private readonly BuildCache? _buildCache = buildCache;
    private Constants _constants = new([]);
    private ProvidedGlobals _provided = new(null);
    private readonly PackageEntries _packageEntries = new();
    private readonly NodeJs _njs = new(root);
    private bool _devServer;
    private bool _isWatching;
    private bool _quiet;
    private DropKinds _drop;
    private bool _isOptimizing;
    private OutputOptions? _output;
    private int _nextPostOrderIndex;
    private AstroPass? _pass;

    /// <summary>
    /// Runs one of the compilers that need Node. The details of a failure are printed over
    /// there, where they are known, so this only takes note of it.
    /// </summary>
    private async Task<JsonDocument> Transpile(string command, string file, params List<string> args)
    {
        var result = await _njs.RunCommand(command, args);

        if (result.RootElement.ValueKind == JsonValueKind.Null)
        {
            ReportFailedCommand(command, file);
        }

        return result;
    }

    private void ReportFailedCommand(string command, string file)
        => _context.AddMessage(new BuildMessage(DiagnosticSeverity.Error, $"The {command} command failed.", file));

    private void Report(BuildMessage message, string text)
    {
        if (_pass?.Site.IsReported(message) == true)
        {
            return;
        }

        _context.AddMessage(message);

        if (!_quiet)
        {
            var severity = message.Severity == DiagnosticSeverity.Error ? "error" : "warning";
            Console.Error.WriteLine($"[netpack] {severity}: {text}");
        }
    }

    /// <summary>
    /// Compiles a stylesheet. What it is made from (e.g. the partials of Sass) is only known
    /// to the compiler and not a part of the graph, but has to be watched nevertheless.
    /// </summary>
    private async Task<string> TranspileStyle(string command, string content, string file)
    {
        var response = await _njs.RunCommand(command, content, file);
        var result = response.Deserialize(SourceGenerationContext.Default.SassCommandResult);

        foreach (var source in result?.Files ?? [])
        {
            _context.WatchedFiles.TryAdd(Path.GetFullPath(source, _context.Root), true);
        }

        if (result is null or { Failed: true })
        {
            ReportFailedCommand(command, file);
        }

        return result?.Css ?? "";
    }

    private Task<string> TranspileSass(string content, string file) => TranspileStyle("sass", content, file);

    private Task<string> TranspileLess(string content, string file) => TranspileStyle("less", content, file);

    private Task<string> TranspilePostCss(string content, string file) => TranspileStyle("postcss", content, file);

    private async Task<string> TranspileCodegen(string file)
    {
        var result = await Transpile("codegen", file, file);
        return result.Deserialize(SourceGenerationContext.Default.String) ?? "";
    }

    public BundlerContext Context => _context;

    public static Task<Traverse> From(string path) => From(path, [], []);

    public static Task<Traverse> From(string path, IEnumerable<string> externals, IEnumerable<string> shared, ModuleIdMap? moduleIds = null, bool devServer = false, Platform platform = Platform.Web, IReadOnlyDictionary<string, string>? defines = null, IReadOnlyDictionary<string, string>? aliases = null, IReadOnlyDictionary<string, string>? loaders = null, IEnumerable<string>? conditions = null, bool externalPackages = false, string? mode = null, IReadOnlyDictionary<string, string>? envVars = null, DirectoryListingCache? directoryFiles = null, BuildCache? buildCache = null, CodegenCache? codegenCache = null, RenderCache? renderCache = null, PassContext? passContext = null, BuildSnapshot? snapshot = null, NetPack.Config.SplitChunksConfig? splitChunks = null, IReadOnlyDictionary<string, IReadOnlyList<NetPack.Plugins.HookBinding>>? hookModules = null, CssMode cssMode = CssMode.Auto, bool quiet = false, bool isWatching = false, SyntaxTarget? target = null, IReadOnlyDictionary<string, string>? provide = null, DropKinds drop = DropKinds.None, bool isOptimizing = false, IEnumerable<string>? otherEntries = null, bool hydratable = false, OutputOptions? output = null)
    {
        var settings = new BuildSettings([path, .. otherEntries ?? []])
        {
            Externals = externals,
            Shared = shared,
            ModuleIds = moduleIds,
            DevServer = devServer,
            Platform = platform,
            Defines = defines,
            Aliases = aliases,
            Loaders = loaders,
            Conditions = conditions,
            ExternalPackages = externalPackages,
            Mode = mode,
            EnvVars = envVars,
            DirectoryFiles = directoryFiles,
            BuildCache = buildCache,
            CodegenCache = codegenCache,
            RenderCache = renderCache,
            PassContext = passContext,
            Snapshot = snapshot,
            SplitChunks = splitChunks,
            HookModules = hookModules,
            CssMode = cssMode,
            IsQuiet = quiet,
            IsWatching = isWatching,
            Target = target,
            Provide = provide,
            Drop = drop,
            IsOptimizing = isOptimizing,
            IsHydratable = hydratable,
            Output = output,
        };
        return AstroSite.FindPages(settings.Entries) is { } pages ? BuildSite(settings, pages) : Build(settings);
    }

    /// <summary>The parameters of <c>From</c>. A site consists of several builds, which have
    /// most of them in common.</summary>
    private sealed record BuildSettings(IReadOnlyList<string> Entries)
    {
        public IEnumerable<string> Externals { get; init; } = [];
        public IEnumerable<string> Shared { get; init; } = [];
        public ModuleIdMap? ModuleIds { get; init; }
        public bool DevServer { get; init; }
        public Platform Platform { get; init; }
        public IReadOnlyDictionary<string, string>? Defines { get; init; }
        public IReadOnlyDictionary<string, string>? Aliases { get; init; }
        public IReadOnlyDictionary<string, string>? Loaders { get; init; }
        public IEnumerable<string>? Conditions { get; init; }
        public bool ExternalPackages { get; init; }
        public string? Mode { get; init; }
        public IReadOnlyDictionary<string, string>? EnvVars { get; init; }
        public DirectoryListingCache? DirectoryFiles { get; init; }
        public BuildCache? BuildCache { get; init; }
        public CodegenCache? CodegenCache { get; init; }
        public RenderCache? RenderCache { get; init; }
        public PassContext? PassContext { get; init; }
        public BuildSnapshot? Snapshot { get; init; }
        public NetPack.Config.SplitChunksConfig? SplitChunks { get; init; }
        public IReadOnlyDictionary<string, IReadOnlyList<NetPack.Plugins.HookBinding>>? HookModules { get; init; }
        public CssMode CssMode { get; init; }
        public bool IsQuiet { get; init; }
        public bool IsWatching { get; init; }
        public SyntaxTarget? Target { get; init; }
        public IReadOnlyDictionary<string, string>? Provide { get; init; }
        public DropKinds Drop { get; init; }
        public bool IsOptimizing { get; init; }
        public bool IsHydratable { get; init; }

        /// <summary>What the result is going to be written with, if that is known already.</summary>
        public OutputOptions? Output { get; init; }

        /// <summary>Set if this build is a part of an Astro site.</summary>
        public AstroPass? Pass { get; init; }
    }

    private static async Task<Traverse> Build(BuildSettings settings, Func<Traverse, Task>? prepare = null)
    {
        // The project is the one of the first entry point.
        var entries = settings.Entries;
        var shared = settings.Shared;
        var isDevServer = settings.DevServer;
        var mode = settings.Mode;
        var root = Path.GetDirectoryName(entries[0])!;
        var packageRoot = FindRoot(root);
        var features = await FindFeatures(packageRoot);
        var traverse = new Traverse(packageRoot ?? root, features, settings.ModuleIds, settings.DirectoryFiles, settings.BuildCache) { _devServer = isDevServer, _isWatching = isDevServer || settings.IsWatching, _quiet = settings.IsQuiet, _drop = settings.Drop, _isOptimizing = settings.IsOptimizing, _output = settings.Output, _pass = settings.Pass };

        if ((features & (FeatureFlags.Sass | FeatureFlags.Less | FeatureFlags.PostCss)) != 0)
        {
            // Most likely it is going to be used, and then everything else waits for it.
            traverse._njs.EnsureStarted();
        }

        traverse.Context.CodegenCache = settings.CodegenCache;
        traverse.Context.RenderCache = settings.RenderCache;
        traverse.Context.PassContext = settings.PassContext;
        traverse.Context.Snapshot = settings.Snapshot;
        traverse.Context.SplitChunks = settings.SplitChunks;
        traverse.Context.Platform = PlatformTargets.For(settings.Platform);
        traverse.Context.Target = settings.Target ?? SyntaxTarget.Latest;
        traverse.Context.EnvVars = settings.EnvVars ?? new Dictionary<string, string>();
        traverse.SetDefines(BuildDefines(settings.Defines, settings.EnvVars, isDevServer, mode));
        traverse._provided = new ProvidedGlobals(settings.Provide);
        traverse.Context.Loaders = NormalizeLoaders(settings.Loaders);
        traverse.Context.UserConditions = settings.Conditions is null ? [] : [.. settings.Conditions];
        traverse.Context.ExternalPackages = settings.ExternalPackages;
        ApplyAliases(traverse.Context, settings.Aliases);
        var tsConfig = TsConfigOptions.Load(Path.Combine(packageRoot ?? root, "tsconfig.json"));
        traverse.Context.KeepUnusedImports = tsConfig.KeepUnusedImports;
        var (defaultJsxFactory, defaultJsxFragmentFactory, defaultJsxImportModule, defaultJsxImportIdentifier) = await FindDefaultJsxRuntime(packageRoot);
        traverse.Context.JsxFactory = tsConfig.JsxFactory;
        traverse.Context.JsxFragmentFactory = tsConfig.JsxFragmentFactory;
        traverse.Context.DefaultJsxFactory = defaultJsxFactory;
        traverse.Context.DefaultJsxFragmentFactory = defaultJsxFragmentFactory;
        traverse.Context.DefaultJsxImportModule = defaultJsxImportModule;
        traverse.Context.DefaultJsxImportIdentifier = defaultJsxImportIdentifier;
        traverse.Context.JsxImportSource = tsConfig.JsxImportSource
            ?? (tsConfig.Jsx is "react-jsx" or "react-jsxdev" ? defaultJsxImportModule ?? "react" : null);
        // The other one does not exist in the production build of React.
        traverse.Context.UsesJsxDevRuntime = tsConfig.Jsx == "react-jsxdev" && IsDevelopment(isDevServer, mode);
        traverse.Context.Decorators = new(tsConfig.HasLegacyDecorators, tsConfig.HasDecoratorMetadata, tsConfig is { HasLegacyDecorators: true, DefinesFields: false });
        traverse.Context.AngularDecorators = new(true, tsConfig.HasDecoratorMetadata, !tsConfig.HasDefinedFields(hasLegacyDecorators: true));

        if (settings.Pass is not null && traverse.Context.JsxImportSource is null && tsConfig is { JsxFactory: null, Jsx: null or "preserve" })
        {
            // Astro uses the automatic runtime unless the project says something else.
            traverse.Context.JsxImportSource = defaultJsxImportModule
                ?? (await traverse.ResolveFromNodeModules(traverse.Context.Root, "react/jsx-runtime") is not null ? "react" : null);
        }

        traverse.Context.UseSolid = await FindSolidRuntime(packageRoot);
        traverse.Context.IsHydratable = settings.IsHydratable;

        if (traverse.Context.UseSolid)
        {
            traverse._njs.EnsureStarted();

            // Libraries provide their components as JSX for this condition, as only the
            // application knows what they have to be compiled for. During development there
            // is another build of Solid, which solid-refresh depends on.
            var isDevelopment = isDevServer && IsDevelopment(isDevServer, mode);
            traverse.Context.UserConditions = [.. traverse.Context.UserConditions, "solid", .. isDevelopment ? new[] { "development" } : []];
            traverse.Context.SolidRefresh = isDevelopment && traverse.Context.Platform.HasDocument
                && await traverse.ResolveFromNodeModules(traverse.Context.Root, "solid-refresh") is not null;
        }

        if (!IsDevelopment(isDevServer, mode) && await traverse.ResolveFromNodeModules(traverse.Context.Root, AngularScripts.Runtime) is not null)
        {
            // The Angular CLI does the same: there are no checks that only help to find mistakes.
            traverse.SetDefines(AngularScripts.AddDefines(traverse.Context.Defines));
        }

        // Resolve the CSS output mode: `auto` picks link for an HTML entry, none
        // for a JS/TS entry. Stored resolved so the rest of the build never sees Auto.
        var isHtmlEntry = settings.Pass is not null || entries.Any(m => m.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
            || m.EndsWith(".htm", StringComparison.OrdinalIgnoreCase));
        traverse.Context.CssMode = settings.CssMode == CssMode.Auto
            ? (isHtmlEntry ? CssMode.Link : CssMode.None)
            : settings.CssMode;
        traverse.Context.HasDefaultCss = settings.CssMode == CssMode.Auto;
        traverse.Context.Externals = [.. settings.Externals, .. shared];
        traverse.Context.Shared = [.. shared];

        // Register preset hooks as taps on the build's hook containers, executed
        // over this instance's Node bridge. Only when there are hooks — a hook-less
        // build leaves Context.Hooks null and never touches the bridge for hooks.
        if (settings.HookModules is { Count: > 0 })
        {
            var buildHooks = new NetPack.Plugins.BuildHooks();
            NetPack.Plugins.PresetHooks.Bind(buildHooks, settings.HookModules, new NetPack.Plugins.NodeHookRunner(traverse._njs), traverse.Context.Root);
            traverse.Context.Hooks = buildHooks;
        }

        if (prepare is not null)
        {
            await prepare(traverse);
        }

        await traverse.Run(entries, shared);
        return traverse;
    }

    private void SetDefines(IReadOnlyList<KeyValuePair<string, string>> defines)
    {
        _context.Defines = defines;
        _constants = new Constants([.. defines, .. _context.EnvVars.Select(m => KeyValuePair.Create($"import.meta.env.{m.Key}", m.Value))]);
    }

    /// <summary>
    /// Builds the effective <c>--define</c> table: the built-in
    /// <c>process.env.NODE_ENV</c> and <c>import.meta.env.MODE</c> (development on the
    /// dev server, production otherwise) overlaid with the user's entries, then ordered
    /// longest-key-first for safe sequential text replacement. A non-empty
    /// <c>mode</c> overrides the dev-server/production default. Exactly one of
    /// <c>import.meta.env.DEV</c> and <c>PROD</c> is true: with a mode of its own, e.g.
    /// <c>staging</c>, it is what the output is made for that decides.
    /// </summary>
    private static IReadOnlyList<KeyValuePair<string, string>> BuildDefines(IReadOnlyDictionary<string, string>? defines, IReadOnlyDictionary<string, string>? envVars, bool devServer, string? mode)
    {
        var defaultMode = GetMode(devServer, mode);
        var isDevelopment = IsDevelopment(devServer, mode);

        var map = new Dictionary<string, string>
        {
            ["process.env.NODE_ENV"] = $"'{defaultMode}'",
            ["import.meta.env.MODE"] = $"'{defaultMode}'",
            ["import.meta.env.DEV"] = isDevelopment ? "true" : "false",
            ["import.meta.env.PROD"] = isDevelopment ? "false" : "true",
        };

        // The user may have a variable of that name.
        foreach (var name in envVars?.Keys ?? [])
        {
            map.Remove($"import.meta.env.{name}");
        }

        if (defines is not null)
        {
            foreach (var (key, value) in defines)
            {
                map[key] = value;
            }
        }

        return [.. map.OrderByDescending(kv => kv.Key.Length)];
    }

    private static string GetMode(bool devServer, string? mode)
        => !string.IsNullOrEmpty(mode) ? mode : devServer ? "development" : "production";

    private static bool IsDevelopment(bool devServer, string? mode)
        => GetMode(devServer, mode) is var actual && (actual == "development" || (devServer && actual != "production"));

    private static IReadOnlyDictionary<string, string> NormalizeLoaders(IReadOnlyDictionary<string, string>? loaders)
    {
        var map = new Dictionary<string, string>();

        if (loaders is not null)
        {
            foreach (var (extension, loader) in loaders)
            {
                var key = extension.StartsWith('.') ? extension : "." + extension;
                map[key.ToLowerInvariant()] = loader.ToLowerInvariant();
            }
        }

        return map;
    }

    private static void ApplyAliases(BundlerContext context, IReadOnlyDictionary<string, string>? aliases)
    {
        if (aliases is null)
        {
            return;
        }

        foreach (var (from, to) in aliases)
        {
            // A path target (relative or absolute) resolves from the working
            // directory so it is importer-independent; a bare specifier is left
            // as-is to go through normal package resolution.
            var target = to.StartsWith('.') || Path.IsPathRooted(to)
                ? CombinePath(Environment.CurrentDirectory, to)
                : to;
            context.Aliases[from] = target;
        }
    }

    private async Task Run(IEnumerable<string> entryPoints, IEnumerable<string> shared)
    {
        // Compiler + compilation lifecycle hooks fire before any module is built.
        FireSync(_context.Hooks?.Compiler.Initialize);
        await FireAsync(_context.Hooks?.Compiler.BeforeRun);
        await FireAsync(_isWatching ? _context.Hooks?.Compiler.WatchRun : _context.Hooks?.Compiler.Run);
        await FireAsync(_context.Hooks?.Compiler.BeforeCompile);
        FireSync(_context.Hooks?.Compiler.Compile);
        FireSync(_context.Hooks?.Compiler.ThisCompilation);
        await FireAsync(_context.Hooks?.Compiler.Compilation);
        await FireAsync(_context.Hooks?.Compiler.Make);

        var pc = _context.PassContext;
        if (pc is not null)
        {
            pc.Store(IncrementalPass.BuildModuleGraph, "started", true);
        }

        var entries = new List<Node>();

        foreach (var entryPoint in entryPoints)
        {
            if (_pass is { Kind: AstroPassKind.Client } pass && pass.Site.IsPages(entryPoint))
            {
                entries.AddRange(await AddPages(pass.Site));
                continue;
            }

            var entry = IsVirtual(entryPoint) ? entryPoint : await Resolve(_context.Root, entryPoint);
            var name = Path.GetFileName(entry);

            switch (name)
            {
                // special case - Module / Native Federation
                case "federation.json":
                    await AddFederation(entry);
                    break;
                default:
                    entries.Add(await AddEntry(entry));
                    break;
            }
        }

        foreach (var name in shared)
        {
            await AddNewBundle(await Resolve(_context.Root, name));
        }

        _packageEntries.Unify(_context);
        CompleteBundles();
        _orderedChildren = [];
        AssignPostOrderIndices();
        RegisterCssImports();

        if (_pass is { Kind: AstroPassKind.Server })
        {
            CollectPageStyles(_pass.Site);
        }

        _orderedChildren = null;

        // CSS code splitting: compute shared CSS and create separate chunks
        var cssSheets = _context.HasDefaultCss ? null : new CssSheets(_context, FindCssImports);
        IDictionary<Node, string> sharedCss = new Dictionary<Node, string>();

        if (cssSheets is null)
        {
            var cssSplitter = new CssChunkSplitter(_context);
            sharedCss = cssSplitter.ComputeSharedCss();
            cssSplitter.CreateSharedCssBundles(sharedCss);
        }

        // Detect ordering conflicts among shared CSS modules
        DetectCssOrderConflicts();

        if (Environment.GetEnvironmentVariable("NETPACK_DEBUG_CSS_ORDER") == "1")
        {
            DebugCssOrder(_context);
        }

        await TransformCssModules(sharedCss, cssSheets);
        cssSheets?.Apply();

        if (_devServer && entries.Count > 0)
        {
            await SetupReactRefresh(entries);
        }

        if (pc is not null)
        {
            pc.Store(IncrementalPass.BuildModuleGraph, "completed", _context.Modules.Count);
        }

        foreach (var message in LinkChecker.Check(_context))
        {
            Report(message, message.ToString());
        }

        await FireAsync(_context.Hooks?.Compiler.FinishMake);
        await FireAsync(_context.Hooks?.Compilation.FinishModules);

        Finish();
    }

    // -- hook firing helpers -----------------------------------------------

    private NetPack.Plugins.CompilerContext CompilerHookContext() => new() { IsDevelopment = _devServer };

    private NetPack.Plugins.CompilationContext CompilationHookContext()
        => new() { BundlerContext = _context, IsDevelopment = _devServer };

    private Task FireAsync(NetPack.Plugins.SeriesHook<NetPack.Plugins.CompilerContext>? hook)
        => hook is null || hook.Count == 0 ? Task.CompletedTask : hook.CallAsync(CompilerHookContext());

    private Task FireAsync(NetPack.Plugins.SeriesHook<NetPack.Plugins.CompilationContext>? hook)
        => hook is null || hook.Count == 0 ? Task.CompletedTask : hook.CallAsync(CompilationHookContext());

    private void FireSync(NetPack.Plugins.SyncHook<NetPack.Plugins.CompilerContext>? hook)
    {
        if (hook is not null && hook.Count > 0)
        {
            hook.Call(CompilerHookContext());
        }
    }

    private void FireSync(NetPack.Plugins.SyncHook<NetPack.Plugins.CompilationContext>? hook)
    {
        if (hook is not null && hook.Count > 0)
        {
            hook.Call(CompilationHookContext());
        }
    }

    private Task FireModuleAsync(NetPack.Plugins.SeriesHook<NetPack.Plugins.ModuleBuildContext>? hook, Node module)
        => hook is null || hook.Count == 0
            ? Task.CompletedTask
            : hook.CallAsync(new NetPack.Plugins.ModuleBuildContext
            {
                BundlerContext = _context,
                Module = module,
                IsDevelopment = _devServer,
            });

    /// <summary>
    /// Enables React Fast Refresh when the project has <c>react-refresh</c>
    /// installed: bundles its runtime and flags the context so the JS bundle
    /// instruments component modules. A no-op (normal HMR) when the package is
    /// absent.
    /// </summary>
    private async Task SetupReactRefresh(IReadOnlyList<Node> entries)
    {
        var runtimePath = await ResolveFromNodeModules(_context.Root, "react-refresh/runtime");

        if (runtimePath is null)
        {
            return;
        }

        // Usually the entry point is a page, in which case it is about its scripts. Any of
        // them may be the first one to load React.
        foreach (var node in entries.SelectMany(m => m.References.Append(m)).Distinct().ToList())
        {
            if (_context.Bundles.TryGetValue(node, out var bundle) && bundle is JsBundle)
            {
                var runtimeNode = await AddToBundle(bundle, runtimePath);
                node.Children.Add(runtimeNode);
                _context.ReactRefresh = true;
                _context.ReactRefreshRuntime = runtimeNode;
            }
        }
    }

    private void Finish()
    {
        var pc = _context.PassContext;
        if (pc is not null)
        {
            pc.Store(IncrementalPass.FinishModules, "started", true);
        }

        // Assign deterministic post-order indices by running a DFS that follows
        // Children in sorted order. This runs after the full graph is built,
        // so it is independent of the non-deterministic resolution order during
        // parallel import processing.
        AssignPostOrderIndices();

        var bundles = _context.Bundles;
        var strategy = ChunkStrategyFactory.Create(_context.SplitChunks);
        var graphs = strategy.GroupChunks(bundles.Keys.Where(m => !m.IsStandalone), _context);

        foreach (var script in bundles.Keys.Where(m => m.IsStandalone))
        {
            graphs[script] = GetStandaloneModules(script);
        }

        var modules = _context.Modules.Values.ToHashSet();

        foreach (var graph in graphs)
        {
            if (!bundles.TryGetValue(graph.Key, out var bundle))
            {
                // Either a chunk made up for what others share, or a module that was known
                // already when something referred to it as an entry point.
                bundle = CreateBundle(graph.Key, modules.Contains(graph.Key) ? BundleFlags.None : BundleFlags.Shared);
                bundles.TryAdd(graph.Key, bundle);
            }

            // Sort modules by post-order index so the bundle factory registry
            // emits them in declaration / evaluation order, which is the
            // foundation for deterministic CSS ordering.
            bundle.Items = [.. graph.Value.OrderBy(n => n.PostOrderIndex).ThenBy(n => n.FileName, StringComparer.Ordinal)];
        }

        AssignUniqueNames(bundles.Values);

        // Rendering runs in parallel, so hand out the ids before. Otherwise they would
        // differ between two builds of the same input.
        foreach (var node in _context.JsFragments.Keys.OrderBy(n => n.PostOrderIndex).ThenBy(n => n.FileName, StringComparer.Ordinal))
        {
            _context.GetModuleId(node);
        }

        if (_context.PassContext is not null)
        {
            _context.PassContext.Store(IncrementalPass.FinishModules, "completed", _context.Bundles.Count);
            _context.PassContext.Store(IncrementalPass.BuildChunkGraph, "completed", _context.Bundles.Count);
        }
    }

    /// <summary>
    /// All bundles are written to one directory, wherever the modules come from. So the
    /// second <c>index.js</c> needs another name, or it would replace the first one.
    /// </summary>
    private void AssignUniqueNames(IEnumerable<Bundle> bundles)
    {
        AssignEntryNames(bundles);

        // Entry points and shared dependencies are referred to by name from the outside.
        var dependencies = _context.Dependencies.Select(m => m.Entry).ToHashSet();
        var ordered = bundles
            .OrderBy(m => m.IsPrimary ? 0 : dependencies.Contains(m.Name) ? 1 : 2)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.IsStandalone)
            .ToList();
        var all = ordered.Select(m => m.GetFileName()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var bundle in ordered)
        {
            if (!taken.Add(bundle.GetFileName()))
            {
                var name = bundle.BaseName;
                var number = 2;

                while (!all.Add($"{name}-{number}{bundle.Type}"))
                {
                    number++;
                }

                bundle.UniqueName = $"{name}-{number}";
            }
        }
    }

    /// <summary>
    /// Entry points with the same name get that of their folder, too: <c>home/index.html</c>
    /// and <c>about/index.html</c> are <c>home-index.html</c> and <c>about-index.html</c>. A
    /// number would do as well, but nobody could tell which one is which. The folders are
    /// relative to the one that all of them are in, so <c>index.html</c> next to
    /// <c>about/index.html</c> keeps its name.
    /// </summary>
    private static void AssignEntryNames(IEnumerable<Bundle> bundles)
    {
        foreach (var group in bundles.Where(m => m.IsPrimary).GroupBy(m => m.GetFileName(), StringComparer.OrdinalIgnoreCase))
        {
            var entries = group.ToList();

            if (entries.Count < 2)
            {
                continue;
            }

            var folder = entries[0].Root.ParentDir;

            while (entries.Any(m => !IsInside(folder, m.Name)) && Path.GetDirectoryName(folder) is { } parent)
            {
                folder = parent;
            }

            foreach (var entry in entries.Where(m => IsInside(folder, m.Name)))
            {
                var parts = Path.GetRelativePath(folder, entry.Root.ParentDir).Split('/', '\\').Where(m => m != ".");
                entry.UniqueName = string.Join('-', parts.Append(entry.BaseName));
            }
        }

        // They may be on different drives.
        static bool IsInside(string folder, string file)
            => Path.GetRelativePath(folder, file) is var path && !Path.IsPathRooted(path) && path.Split('/', '\\')[0] != "..";
    }

    /// <summary>
    /// A module that something loads on demand (or a page refers to) is the start of a
    /// bundle. If it is imported elsewhere, too, it depends on which of the two was found
    /// first whether there is one by now.
    /// </summary>
    private void CompleteBundles()
    {
        foreach (var node in _context.Modules.Values.SelectMany(m => m.References).Distinct())
        {
            if (!_context.Bundles.ContainsKey(node) && TryCreateBundle(node, BundleFlags.None, out var bundle))
            {
                _context.Bundles.TryAdd(node, bundle);
            }
        }

        RemoveUnusedBundles();
    }

    /// <summary>
    /// What a worker loads on demand is included in its script, i.e. does not need a bundle
    /// unless something else loads it, too.
    /// </summary>
    private void RemoveUnusedBundles()
    {
        if (!_context.Bundles.Values.Any(m => m.IsStandalone))
        {
            return;
        }

        var referenced = _context.Modules.Values.SelectMany(m => m.References).ToHashSet();
        var seen = new HashSet<Node>();
        var pending = new Stack<Node>(_context.Bundles.Where(m => m.Value.IsPrimary || !referenced.Contains(m.Key)).Select(m => m.Key));

        while (pending.TryPop(out var node))
        {
            if (!seen.Add(node))
            {
                continue;
            }

            if (node.IsStandalone)
            {
                // Pages, stylesheets, and further workers are files of their own even there.
                foreach (var target in GetStandaloneModules(node).SelectMany(m => m.References).Where(m => !IsIncluded(m)))
                {
                    pending.Push(target);
                }

                continue;
            }

            foreach (var target in node.Children.Concat(node.References))
            {
                pending.Push(target);
            }
        }

        foreach (var node in _context.Bundles.Keys)
        {
            if (!seen.Contains(node))
            {
                _context.Bundles.TryRemove(node, out _);
            }
        }
    }

    /// <summary>Tells whether a file that is not needed right away becomes a part of the
    /// script that refers to it, if that has to work on its own.</summary>
    private static bool IsIncluded(Node reference) => reference.Type is ".js" or ".codegen" && !reference.IsStandalone;

    /// <summary>Provides everything that a script consists of if it has to work on its own.</summary>
    private static HashSet<Node> GetStandaloneModules(Node root)
    {
        var modules = new HashSet<Node>();
        var pending = new Stack<Node>([root]);

        while (pending.TryPop(out var node))
        {
            if (modules.Add(node))
            {
                foreach (var target in node.Children.Concat(node.References.Where(IsIncluded)))
                {
                    pending.Push(target);
                }
            }
        }

        return modules;
    }

    /// <summary>
    /// Assigns deterministic post-order indices to all modules by walking the
    /// graph from each entry point in source order, i.e. in the order of evaluation.
    /// That way, CSS files that appear earlier in import lists get lower post-order
    /// indices.
    /// </summary>
    private void AssignPostOrderIndices()
    {
        _nextPostOrderIndex = 0;
        var seen = new HashSet<Node>();

        foreach (var bundle in _context.Bundles.Values.OrderBy(b => !b.IsPrimary).ThenBy(b => b.Name, StringComparer.Ordinal))
        {
            WalkPostOrder(bundle.Root, seen);
        }
    }

    /// <summary>
    /// The children in the order of the references to them. As they are resolved in
    /// parallel, the node itself knows them in the order they happened to be found.
    /// </summary>
    private IEnumerable<Node> GetOrderedChildren(Node node)
    {
        if (node.Children.Count < 2)
        {
            return node.Children;
        }

        if (_orderedChildren?.TryGetValue(node, out var known) == true)
        {
            return known;
        }

        IEnumerable<Node> references = _context.JsFragments.TryGetValue(node, out var js) ? js.Replacements.Values
            : _context.CssFragments.TryGetValue(node, out var css) ? css.Replacements.Values
            : _context.HtmlFragments.TryGetValue(node, out var html) ? html.Replacements.Values
            : [];
        var pending = new HashSet<Node>(node.Children);
        var children = new List<Node>(pending.Count);

        foreach (var reference in references)
        {
            if (pending.Remove(reference))
            {
                children.Add(reference);
            }
        }

        // What nothing in the code refers to, e.g. something that was added by a hook.
        children.AddRange(pending.OrderBy(n => n.FileName, StringComparer.Ordinal));
        _orderedChildren?.Add(node, children);
        return children;
    }

    // Only set as long as the graph does not change, but is looked at several times.
    private Dictionary<Node, List<Node>>? _orderedChildren;

    /// <summary>
    /// Iterative post-order DFS using a manual stack. Walks Children in sorted
    /// order for deterministic indices without risking stack overflow on deep
    /// import chains or cyclic graphs.
    /// </summary>
    private void WalkPostOrder(Node root, HashSet<Node> seen)
    {
        if (!seen.Add(root)) return;

        // Stack entries: (node, enumerator over children, state)
        // state 0 = first visit (need to push children), 1 = children done
        var stack = new Stack<(Node Node, IEnumerator<Node> Enumerator, int State)>();
        stack.Push((root, GetOrderedChildren(root).GetEnumerator(), 0));

        while (stack.Count > 0)
        {
            var (node, enumerator, state) = stack.Peek();

            if (state == 0)
            {
                // First visit: descend into next unseen child
                while (enumerator.MoveNext())
                {
                    var child = enumerator.Current;
                    if (seen.Add(child))
                    {
                        stack.Push((child, GetOrderedChildren(child).GetEnumerator(), 0));
                        goto next;
                    }
                }

                // All children processed, mark for post-order assignment
                stack.Pop();
                stack.Push((node, enumerator, 1));
            }
            else
            {
                // Post-order: all children are done
                node.PostOrderIndex = _nextPostOrderIndex++;
                stack.Pop();
            }

            next:;
        }
    }

    private Bundle CreateBundle(Node root, BundleFlags flags)
    {
        if (TryCreateBundle(root, flags, out var bundle))
        {
            return bundle;
        }

        throw new NotSupportedException($"No bundle for type '{root.Type}' found.");
    }

    private bool TryCreateBundle(Node root, BundleFlags flags, [NotNullWhen(returnValue: true)] out Bundle? bundle)
    {
        switch (root.Type)
        {
            case ".html":
                bundle = new HtmlBundle(_context, root, flags);
                return true;
            case ".js":
            case ".codegen":
                bundle = new JsBundle(_context, root, flags);
                return true;
            case ".css":
                bundle = new CssBundle(_context, root, flags);
                return true;
            default:
                bundle = default;
                return false;
        }
    }

    /// <summary>The directory of the project that an entry point belongs to.</summary>
    internal static string GetRoot(string file)
    {
        var directory = Path.GetDirectoryName(file)!;
        return FindRoot(directory) ?? directory;
    }

    private static string? FindRoot(string root)
    {
        // Probe for the one file of interest rather than listing the directory: the
        // walk passes through every ancestor, and those can hold thousands of entries.
        for (var current = root; current is not null; current = Directory.GetParent(current)?.FullName)
        {
            if (File.Exists(Path.Combine(current, "package.json")))
            {
                return current;
            }
        }

        return null;
    }

    // Directory -> the closest ancestor (or itself) owning a package.json. Asked for
    // every import, while a project only has a handful of distinct answers. Lives as
    // long as this traversal, so a rebuild sees added or removed manifests.
    private readonly ConcurrentDictionary<string, string?> _packageRoots = new(StringComparer.Ordinal);

    /// <summary>
    /// The memoized form of <see cref="FindRoot"/> for use while the graph is built.
    /// Each directory defers to its parent's memoized answer, so siblings share the
    /// walk and only their own directory needs to be probed.
    /// </summary>
    private string? FindPackageRoot(string directory)
    {
        if (_packageRoots.TryGetValue(directory, out var root))
        {
            return root;
        }

        root = File.Exists(Path.Combine(directory, "package.json"))
            ? directory
            : Directory.GetParent(directory)?.FullName is { } parent ? FindPackageRoot(parent) : null;

        _packageRoots[directory] = root;
        return root;
    }

    private static async Task<FeatureFlags> FindFeatures(string? root)
    {
        var features = FeatureFlags.None;

        if (root is not null)
        {
            var files = Directory.GetFiles(root);
            var packageJsonPath = Path.Combine(root, "package.json");
            var postCssPath = Path.Combine(root, "postcss.config.js");
            using var packageJson = File.OpenRead(packageJsonPath);
            var jsonDoc = await JsonDocument.ParseAsync(packageJson);
            var jsonObj = jsonDoc.RootElement;

            void Inspect(JsonElement element)
            {
                if (element.TryGetProperty("postcss", out _) && files.Contains(postCssPath))
                {
                    features |= FeatureFlags.PostCss;
                }

                if (element.TryGetProperty("sass", out _))
                {
                    features |= FeatureFlags.Sass;
                }

                if (element.TryGetProperty("less", out _))
                {
                    features |= FeatureFlags.Less;
                }
            }

            if (jsonObj.TryGetProperty("dependencies", out var dependencies))
            {
                Inspect(dependencies);
            }

            if (jsonObj.TryGetProperty("devDependencies", out var devDependencies))
            {
                Inspect(devDependencies);
            }
        }

        return features;
    }

    /// <summary>
    /// Picks a default JSX runtime from dependencies when no explicit JSX
    /// factory is configured. If <c>preact</c> is present and <c>react</c> is
    /// absent, JSX lowers to <c>Preact.h</c>/<c>Preact.Fragment</c> and modules
    /// that use JSX automatically import <c>Preact</c> from <c>preact</c>.
    /// </summary>
    private static async Task<(string? Factory, string? FragmentFactory, string? ImportModule, string? ImportIdentifier)> FindDefaultJsxRuntime(string? root)
    {
        if (root is null)
        {
            return default;
        }

        var packageJsonPath = Path.Combine(root, "package.json");

        if (!File.Exists(packageJsonPath))
        {
            return default;
        }

        try
        {
            using var packageJson = File.OpenRead(packageJsonPath);
            using var jsonDoc = await JsonDocument.ParseAsync(packageJson);
            var jsonObj = jsonDoc.RootElement;

            var hasReact = HasDependency(jsonObj, "react");
            var hasPreact = HasDependency(jsonObj, "preact");

            if (hasPreact && !hasReact)
            {
                return ("Preact.h", "Preact.Fragment", "preact", "Preact");
            }
        }
        catch
        {
            // A malformed package.json shouldn't break the build; fall back.
        }

        return default;

        static bool HasDependency(JsonElement rootElement, string name)
        {
            return Has(rootElement, "dependencies", name)
                || Has(rootElement, "devDependencies", name)
                || Has(rootElement, "peerDependencies", name)
                || Has(rootElement, "optionalDependencies", name);
        }

        static bool Has(JsonElement rootElement, string section, string name)
        {
            return rootElement.TryGetProperty(section, out var depObj)
                && depObj.ValueKind == JsonValueKind.Object
                && depObj.TryGetProperty(name, out _);
        }
    }

    /// <summary>
    /// Detects whether the project targets Solid.js: <c>solid-js</c> is a
    /// dependency and <c>react</c> is not. In that case JSX files are compiled
    /// with Solid's official transform (<c>babel-preset-solid</c>) over the Node
    /// bridge rather than netpack's <c>createElement</c> lowering.
    /// </summary>
    private static async Task<bool> FindSolidRuntime(string? root)
    {
        if (root is null)
        {
            return false;
        }

        var packageJsonPath = Path.Combine(root, "package.json");

        if (!File.Exists(packageJsonPath))
        {
            return false;
        }

        try
        {
            using var packageJson = File.OpenRead(packageJsonPath);
            using var jsonDoc = await JsonDocument.ParseAsync(packageJson);
            var jsonObj = jsonDoc.RootElement;

            return HasDependency(jsonObj, "solid-js") && !HasDependency(jsonObj, "react");
        }
        catch
        {
            return false;
        }

        static bool HasDependency(JsonElement rootElement, string name)
            => Has(rootElement, "dependencies", name)
                || Has(rootElement, "devDependencies", name)
                || Has(rootElement, "peerDependencies", name)
                || Has(rootElement, "optionalDependencies", name);

        static bool Has(JsonElement rootElement, string section, string name)
            => rootElement.TryGetProperty(section, out var depObj)
                && depObj.ValueKind == JsonValueKind.Object
                && depObj.TryGetProperty(name, out _);
    }

    /// <summary>
    /// Tells whether a name without <c>./</c> may also be meant to be relative. It never is
    /// in a package: <c>require("stream")</c> next to a <c>stream.js</c> refers to the module
    /// of Node (or to nothing).
    /// </summary>
    private bool CanBeSibling(Node parent, string name)
        => parent.Type is ".css" or ".html"
            || (_context.Platform.BuiltinFallback(name) is null && !parent.IsInPackage);

    private async ValueTask<string> Resolve(string dir, string name, bool isRequire = false, bool canBeSibling = true)
    {
        if (!name.StartsWith('.') && !Path.IsPathFullyQualified(name))
        {
            var result = await ResolveFromNodeModules(dir, name, isRequire) ?? await ResolveFromOwnPackage(dir, name, isRequire);

            if (result is not null)
            {
                return result;
            }

            if (!canBeSibling)
            {
                throw CreateNotFound(dir, name);
            }
        }

        var path = CombinePath(dir, name);

        if (name is "." or ".." || name.EndsWith("/.", StringComparison.Ordinal) || name.EndsWith("/..", StringComparison.Ordinal))
        {
            // Never the file next to it, which happens to have the same name.
            path += Path.DirectorySeparatorChar;
        }

        return await ResolveFromFileSystem(path, isRequire: isRequire) ?? throw CreateNotFound(dir, name);
    }

    private static Exception CreateNotFound(string dir, string name)
        => new($"Could not find the module '{name}' in '{dir}'. Make sure the module is installed (npm install {name}).");

    /// <summary>A package with <c>exports</c> may refer to them by its own name.</summary>
    private async ValueTask<string?> ResolveFromOwnPackage(string dir, string name, bool isRequire)
    {
        if (FindPackageRoot(dir) is not { } root)
        {
            return null;
        }

        var (package, subpath) = SplitPackageSpecifier(name);
        var dependency = await LoadDependency(Path.Combine(root, "package.json"), register: false);
        return dependency.HasExports && dependency.IsNamed(package) && dependency.ResolveExport(subpath, _context.GetConditions(isRequire)) is { } exported
            ? await ResolveFromFileSystem(exported)
            : null;
    }

    /// <summary>
    /// Resolves a package's legacy entry (its <c>main</c>/<c>module</c>/… field).
    /// Normally that field points straight at a file; some packages omit the
    /// extension (e.g. <c>"main": "index"</c>) or point at a directory. Those are
    /// the unhappy path — only when the field is not a file on its own do we retry
    /// with the same extension/index probing used for bare file references, so the
    /// common case stays a single existence check. A field that leads to nothing is
    /// left for the next one.
    /// </summary>
    private string? ResolveEntry(Dependency dependency, bool isRequire)
    {
        var entry = FindEntry(dependency.Entries);

        if (isRequire && entry is not null && FindEntry(dependency.CommonJsEntries) is { } main && main != entry)
        {
            _packageEntries.Add(entry, main);
            return main;
        }

        return entry;
    }

    private string? FindEntry(IEnumerable<string> entries)
    {
        foreach (var entry in entries)
        {
            var file = File.Exists(entry) ? entry : FindFile(entry) ?? FindIndex(entry);

            if (file is not null)
            {
                return file;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolution fallback via TypeScript <c>tsconfig.json</c> path mapping. When a
    /// specifier like <c>@/components</c> doesn't resolve normally, this tries the
    /// aliases from the (once-loaded) tsconfig <c>paths</c>, resolving the first
    /// candidate that exists on disk (with the usual extension/index probing) and
    /// wiring it into the graph exactly as a normal import would be.
    /// </summary>
    private async Task<Node?> ResolveViaTsConfigPaths(
        Bundle? bundle, Node parent, string specifier,
        FileUsage usage)
    {
        // Use the tsconfig closest to the importing file, so each package in a
        // monorepo gets its own path mapping.
        var tsPaths = _context.TsConfig.ForDirectory(parent.ParentDir);

        if (tsPaths is null)
        {
            return null;
        }

        foreach (var candidate in tsPaths.Resolve(specifier))
        {
            var file = await ResolveFromFileSystem(candidate);

            if (file is null)
            {
                continue;
            }

            bundle ??= FindHost(parent, file, usage);
            var module = await AddToBundle(bundle, file, usage);

            if (bundle is null)
            {
                parent.References.Add(module);
            }
            else
            {
                parent.Children.Add(module);
            }

            return module;
        }

        return null;
    }

    /// <summary>
    /// Finds what a path refers to in the order of Node: the file itself, one with an
    /// extension, and only then what is in a directory with that name. A path that ends
    /// with a separator is a directory for sure.
    /// </summary>
    private async ValueTask<string?> ResolveFromFileSystem(string path, bool isPackage = false, bool isRequire = false)
    {
        if (!Path.EndsInDirectorySeparator(path) && FindFile(path) is { } file)
        {
            return file;
        }

        path = Path.TrimEndingDirectorySeparator(path);

        if (Directory.Exists(path))
        {
            var packageJsonPath = Path.Combine(path, "package.json");

            if (File.Exists(packageJsonPath) && ResolveEntry(await LoadDependency(packageJsonPath, register: isPackage), isRequire) is { } entry)
            {
                return entry;
            }

            return FindIndex(path);
        }

        return null;
    }

    private string? FindIndex(string directory)
        => Directory.Exists(directory) ? FindFile(Path.Combine(directory, "index")) : null;

    /// <summary>Finds a file, whether the path contains the extension or not.</summary>
    private string? FindFile(string path)
    {
        var directory = Path.GetDirectoryName(path)!;

        if (_directoryFiles.Find(directory) is { } known)
        {
            if (Probe(known, path) is { } match)
            {
                return match;
            }

            // A module may have been generated (by codegen or a hook) after its directory
            // was first listed, so only a fresh listing can prove that it is missing. If it is
            // the name of a directory this is not about such a module.
            if (Directory.Exists(path))
            {
                return null;
            }
        }

        // The directory may not exist (e.g. a tsconfig "paths" candidate that
        // points nowhere); treat that as "not found" rather than throwing.
        return Directory.Exists(directory) ? Probe(_directoryFiles.Refresh(directory), path) : null;

        static string? Probe(DirectoryListingCache.Listing listing, string path)
        {
            var files = listing.Lookup;

            if (files.Contains(path))
            {
                return path;
            }

            if (listing.MayComplete(path))
            {
                foreach (var extension in ExtensionMap.Keys)
                {
                    var trial = $"{path}{extension}";

                    if (files.Contains(trial))
                    {
                        return trial;
                    }
                }
            }

            // In TypeScript a module is imported by the name that it is going to have.
            string[] sources = Path.GetExtension(path) switch
            {
                ".js" => [".ts", ".tsx"],
                ".jsx" => [".tsx"],
                ".mjs" => [".mts"],
                ".cjs" => [".cts"],
                _ => [],
            };

            foreach (var extension in sources)
            {
                var trial = Path.ChangeExtension(path, extension);

                if (files.Contains(trial))
                {
                    return trial;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Lists the files a context import/require (<c>import(`./dir/${x}.ext`)</c>) can
    /// resolve to: every file under the prefix's directory (recursively) whose path
    /// relative to that directory matches the static prefix and suffix around the
    /// dynamic part. Returns each match's interpolation key (which may contain a
    /// subdirectory, e.g. <c>"en/base"</c>) and the relative specifier
    /// (<c>prefix + key + suffix</c>) for the importer to resolve. The directory not
    /// existing yields no matches; <c>node_modules</c> subtrees are skipped.
    /// </summary>
    private IReadOnlyList<(string Key, string Specifier)> GlobContext(Node importer, string prefix, string suffix)
    {
        // Split the static prefix into a directory part and an optional path prefix:
        // "./icons/icon-" -> dir "./icons/", pathPrefix "icon-" (matched against the
        // file's path relative to the directory).
        var slash = prefix.LastIndexOf('/');
        var dirPart = slash >= 0 ? prefix[..(slash + 1)] : "";
        var pathPrefix = slash >= 0 ? prefix[(slash + 1)..] : prefix;

        var dir = Path.TrimEndingDirectorySeparator(CombinePath(importer.ParentDir, dirPart));
        var matches = new List<(string Key, string Specifier)>();

        foreach (var file in FindFiles(dir, withPackages: false, withHidden: true))
        {
            if (string.Equals(file, importer.FileName, StringComparison.Ordinal))
            {
                continue;
            }

            // The path relative to the globbed directory, with forward slashes, is
            // what the prefix/suffix (and therefore the runtime key) match against.
            var relative = Path.GetRelativePath(dir, file).Replace('\\', '/');

            if (pathPrefix.Length > 0 && !relative.StartsWith(pathPrefix, StringComparison.Ordinal))
            {
                continue;
            }
            if (!relative.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            var keyLength = relative.Length - pathPrefix.Length - suffix.Length;
            if (keyLength <= 0)
            {
                continue;
            }

            var key = relative.Substring(pathPrefix.Length, keyLength);
            matches.Add((key, prefix + key + suffix));
        }

        matches.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return matches;
    }

    /// <summary>
    /// Lists the files in a directory and all below it, and makes sure that the watcher
    /// notices if there is another one later on.
    /// </summary>
    private IEnumerable<string> FindFiles(string directory, bool withPackages, bool withHidden)
    {
        if (!withPackages && directory.Split('/', '\\').Contains("node_modules"))
        {
            yield break;
        }

        if (!Directory.Exists(directory))
        {
            var parent = Path.GetDirectoryName(directory);

            while (parent is not null && !Directory.Exists(parent))
            {
                parent = Path.GetDirectoryName(parent);
            }

            if (parent is not null)
            {
                _context.WatchedDirectories.TryAdd(parent, true);
            }

            yield break;
        }

        var pending = new Stack<string>([directory]);

        while (pending.TryPop(out var current))
        {
            _context.WatchedDirectories.TryAdd(current, true);

            foreach (var file in Directory.EnumerateFiles(current))
            {
                yield return file;
            }

            foreach (var child in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(child);

                if ((withPackages || name != "node_modules") && (withHidden || !name.StartsWith('.')))
                {
                    pending.Push(child);
                }
            }
        }
    }

    /// <summary>
    /// Finds the files for <c>import.meta.glob</c>. The keys are the ones that Vite uses:
    /// relative to the module, or to the project if one of the patterns starts with a
    /// <c>/</c> or <c>**</c>.
    /// </summary>
    private IReadOnlyList<(string Key, string Specifier)>? FindGlobFiles(Node importer, IReadOnlyList<string> texts, bool isExhaustive)
    {
        var patterns = new List<GlobPattern>();

        foreach (var text in texts)
        {
            if (GlobPattern.Parse(text, importer.ParentDir, _context.Root, isExhaustive) is not { } pattern)
            {
                return null;
            }

            patterns.Add(pattern);
        }

        // Someone who asks for `./.config/*` gets it, but `*` does not include it.
        var withHidden = isExhaustive || texts.Any(m => m.Contains("/.", StringComparison.Ordinal) && m.Split('/').Any(n => n.StartsWith('.') && n is not ("." or "..")));
        var isRelative = texts.All(m => m[0] is '.' or '!');
        var excluded = patterns.Where(m => m.IsNegated).ToList();
        var files = patterns.Where(m => !m.IsNegated)
            .SelectMany(m => FindFiles(m.Directory, isExhaustive, withHidden).Where(m.IsMatch))
            .Where(m => m != importer.FileName && !excluded.Any(n => n.IsMatch(m)))
            .Distinct(StringComparer.Ordinal);

        return [.. files.Select(file =>
        {
            var specifier = GetRelativePath(importer.ParentDir, file);
            specifier = specifier.StartsWith('.') ? specifier : $"./{specifier}";
            var path = GetRelativePath(_context.Root, file);
            return (File: file.Replace('\\', '/'), Key: isRelative ? specifier : path.StartsWith("../", StringComparison.Ordinal) ? path : $"/{path}", Specifier: specifier);
        }).OrderBy(m => m.File, StringComparer.Ordinal).Select(m => (m.Key, m.Specifier))];

        static string GetRelativePath(string directory, string file) => Path.GetRelativePath(directory, file).Replace('\\', '/');
    }

    private void ExpandGlobs(Node current, Syntax.Ast.SourceFile ast) => ImportGlob.Expand(
        ast,
        (patterns, isExhaustive) => FindGlobFiles(current, patterns, isExhaustive),
        (node, text) =>
        {
            // For others, e.g. a component, the position is the one in the generated code.
            var (line, column) = current.Extension is ".vue" or ".astro" or ".svelte" ? (0, 0) : ast.GetLineColumn(node.Start) is var position ? (position.Line + 1, position.Column + 1) : default;
            Report(new BuildMessage(DiagnosticSeverity.Error, text, current.FileName, line, column), $"{current.FileName}{(line > 0 ? $":{line}:{column}" : "")}: {text}");
        });

    // Directory -> the closest ancestor (or itself) containing a node_modules folder.
    private readonly ConcurrentDictionary<string, string?> _nodeModulesOwners = new(StringComparer.Ordinal);

    // (node_modules owner, specifier, kind) -> resolved file. Holds successes only.
    private readonly ConcurrentDictionary<(string Owner, string Specifier, bool IsRequire), string> _resolvedPackages = new();

    /// <summary>
    /// Finds where the <c>node_modules</c> lookup for <paramref name="directory"/>
    /// actually starts. The folders in between cannot contribute anything, and
    /// skipping them lets all modules below one owner share its resolution results.
    /// </summary>
    private string? FindNodeModulesOwner(string? directory)
    {
        if (directory is null)
        {
            return null;
        }

        if (_nodeModulesOwners.TryGetValue(directory, out var owner))
        {
            return owner;
        }

        owner = Directory.Exists(Path.Combine(directory, "node_modules"))
            ? directory
            : FindNodeModulesOwner(Directory.GetParent(directory)?.FullName);

        _nodeModulesOwners[directory] = owner;
        return owner;
    }

    private async ValueTask<string?> ResolveFromNodeModules(string? currentDir, string packageName, bool isRequire = false)
    {
        if (FindNodeModulesOwner(currentDir) is not { } owner)
        {
            return null;
        }

        if (_resolvedPackages.TryGetValue((owner, packageName, isRequire), out var known))
        {
            return known;
        }

        var result = await LookupInNodeModules(owner, packageName, isRequire);

        if (result is not null)
        {
            _resolvedPackages[(owner, packageName, isRequire)] = result;
        }

        return result;
    }

    // Path of a package within a node_modules folder -> where it actually is.
    private readonly ConcurrentDictionary<string, string> _packageLocations = new(StringComparer.Ordinal);

    /// <summary>
    /// Finds the folder of a package, which may only be linked in <c>node_modules</c>. As in
    /// Node, it is the actual location that counts: pnpm puts the dependencies of a package
    /// next to it over there, and no matter how many links lead to a package it must
    /// only be bundled once.
    /// </summary>
    private string FindPackageLocation(string owner, string package)
        => _packageLocations.GetOrAdd(CombinePath(owner, "node_modules", package), static (path, start) => PackageLinks.Follow(path, start), owner);

    private async ValueTask<string?> LookupInNodeModules(string? currentDir, string packageName, bool isRequire)
    {
        var (package, subpath) = SplitPackageSpecifier(packageName);

        while (currentDir is not null)
        {
            // The package root is the directory that owns package.json; its
            // "exports" field (when present) is the authoritative resolver.
            var packageRoot = FindPackageLocation(currentDir, package);
            var packageJsonPath = CombinePath(packageRoot, "package.json");

            if (File.Exists(packageJsonPath))
            {
                var dependency = await LoadDependency(packageJsonPath);

                if (dependency.HasExports)
                {
                    var exported = dependency.ResolveExport(subpath, _context.GetConditions(isRequire));

                    if (exported is not null)
                    {
                        if (File.Exists(exported))
                        {
                            return exported;
                        }

                        // Rare: an exports target without an explicit extension.
                        var viaFs = await ResolveFromFileSystem(exported);

                        if (viaFs is not null)
                        {
                            return viaFs;
                        }
                    }

                    // With "exports" present but the subpath unexported we do not
                    // fall through to legacy fields for this package — but keep
                    // walking up in case a shadowing copy higher in the tree does.
                }
                else if (subpath == ".")
                {
                    var entry = ResolveEntry(dependency, isRequire);

                    if (entry is not null)
                    {
                        return entry;
                    }
                }
            }

            // Legacy filesystem resolution: subpaths of packages without
            // "exports", nested packages, and bare file references.
            var nodeModulesPath = subpath == "." ? packageRoot : CombinePath(packageRoot, subpath);

            if (await ResolveFromFileSystem(nodeModulesPath, isPackage: true, isRequire) is { } result)
            {
                return result;
            }

            currentDir = FindNodeModulesOwner(Directory.GetParent(currentDir)?.FullName);
        }

        return null;
    }

    /// <summary>
    /// Splits a bare specifier into its package name and an <c>exports</c>-style
    /// subpath. <c>"react"</c> → (<c>react</c>, <c>.</c>);
    /// <c>"react-dom/client"</c> → (<c>react-dom</c>, <c>./client</c>);
    /// <c>"@angular/common/http"</c> → (<c>@angular/common</c>, <c>./http</c>).
    /// </summary>
    private static (string Package, string Subpath) SplitPackageSpecifier(string specifier)
    {
        var segments = specifier.Split('/');
        var nameSegments = specifier.StartsWith('@') && segments.Length >= 2 ? 2 : 1;
        var package = string.Join('/', segments.Take(nameSegments));
        var rest = segments.Skip(nameSegments).ToArray();
        var subpath = rest.Length > 0 ? "./" + string.Join('/', rest) : ".";
        return (package, subpath);
    }

    private readonly ConcurrentDictionary<string, Dependency> _dependencyCache = new();
    private readonly ConcurrentDictionary<string, bool> _registeredDependencies = new(StringComparer.Ordinal);

    /// <summary>
    /// Loads (and caches) the <see cref="Dependency"/> for a package.json. When
    /// <paramref name="register"/> is true it is also added to
    /// <see cref="BundlerContext.Dependencies"/> — the set of third-party packages
    /// used for licenses/audit/savings. The <c>browser</c>-field lookups pass
    /// <c>false</c>: they consult a package's map but must not enrol the importing
    /// app's own (often name-less) package as a dependency.
    /// </summary>
    private async ValueTask<Dependency> LoadDependency(string packageJsonPath, bool register = true)
    {
        if (!_dependencyCache.TryGetValue(packageJsonPath, out var dependency))
        {
            using var packageJson = File.OpenRead(packageJsonPath);
            // Not disposed: the parsed element is retained by the Dependency.
            var jsonDoc = await JsonDocument.ParseAsync(packageJson);
            // Concurrent importers may race to load the same manifest; all of them
            // continue with whichever instance got stored first.
            dependency = _dependencyCache.GetOrAdd(packageJsonPath, new Dependency(packageJsonPath, jsonDoc.RootElement, _context.Platform.UseBrowserField));
        }

        if (register && _registeredDependencies.TryAdd(packageJsonPath, true))
        {
            _context.Dependencies.Add(dependency);
        }

        return dependency;
    }

    // Directory -> path of the manifest in there. It is looked up twice for each import.
    private readonly ConcurrentDictionary<string, string> _manifests = new(StringComparer.Ordinal);

    private ValueTask<Dependency> LoadOwnerManifest(string packageRoot)
        => LoadDependency(_manifests.GetOrAdd(packageRoot, static root => Path.Combine(root, "package.json")), register: false);

    /// <summary>
    /// Consults the <c>browser</c> object-map of the package that owns
    /// <paramref name="parent"/> for a bare <paramref name="specifier"/>. Returns
    /// the remap/stub outcome, or <see cref="Dependency.BrowserOverride.None"/> when
    /// there is no owning package or no matching entry.
    /// </summary>
    private async ValueTask<Dependency.BrowserOverride> ResolveBrowserOverride(Node parent, string specifier)
    {
        var owner = FindPackageRoot(parent.ParentDir);
        if (owner is null)
        {
            return Dependency.BrowserOverride.None;
        }

        var dependency = await LoadOwnerManifest(owner);
        return dependency.ResolveBrowser(specifier);
    }

    /// <summary>
    /// Consults the <c>browser</c> object-map of the package that owns a resolved
    /// <paramref name="file"/> for a relative-file remap/stub (e.g.
    /// <c>"./node.js": "./browser.js"</c>). Returns the outcome, or
    /// <see cref="Dependency.BrowserOverride.None"/> when there is no match.
    /// </summary>
    private async ValueTask<Dependency.BrowserOverride> ResolveBrowserFileOverride(string file)
    {
        var owner = FindPackageRoot(Path.GetDirectoryName(file)!);
        if (owner is null)
        {
            return Dependency.BrowserOverride.None;
        }

        var dependency = await LoadOwnerManifest(owner);
        return dependency.ResolveBrowserFile(file);
    }

    /// <summary>
    /// A single shared empty JS module, used to satisfy a <c>browser: { "x": false }</c>
    /// stub: it exports nothing, so a default import resolves to an empty object and
    /// named imports are <c>undefined</c> — matching Node's browser-field semantics.
    /// </summary>
    private async Task<Node> AddEmptyModule(Bundle bundle, Node parent)
    {
        const string key = "\0netpack-empty.js";

        var node = _context.Modules.GetOrAdd(key, k => new Node(k, 0));

        if (!_context.JsFragments.ContainsKey(node))
        {
            var fragment = await ParseJsModule(bundle, node, "");
            _context.JsFragments.TryAdd(node, fragment);
        }

        parent.Children.Add(node);
        return node;
    }

    /// <summary>
    /// An <c>import()</c> gets a chunk of its own, but only code can be one. Everything
    /// else (JSON, styles, assets, …) stays with the module that asks for it, i.e. goes
    /// to the bundle returned here.
    /// </summary>
    private static Bundle? FindHost(Node parent, string file, FileUsage usage)
        => usage.Loader is not null ? parent.Host : Helpers.GetType(Path.GetExtension(file)) is ".js" or ".codegen" or ".html" ? null : parent.Host;

    /// <summary>
    /// Handles a reference found by one of the visitors. A visitor reports all of a
    /// module's references in one go, so each is moved to the thread pool right away;
    /// otherwise a barrel file would resolve and open its (possibly thousands of)
    /// imports one after the other before any of them is parsed.
    /// </summary>
    private Task<Node?> ProcessReference(Bundle? bundle, Node parent, string name, ReferenceOptions variant)
        => Task.Run(() => InnerProcess(bundle, parent, name, variant));

    /// <summary>Handles a <c>require</c>, for which a package may provide another file.</summary>
    private Task<Node?> ProcessRequire(Bundle? bundle, Node parent, string name, ReferenceOptions variant)
        => Task.Run(() => InnerProcess(bundle, parent, name, variant, isRequire: true));

    private const string StyleSheetLoader = "stylesheet";
    private const string StyleTextLoader = "styletext";

    /// <summary>
    /// Translates the import attributes to what they mean for a file that is part of the
    /// build. Null if it is handled that way anyway.
    /// </summary>
    private string? GetLoader(Node parent, string name, IReadOnlyList<Syntax.Ast.ImportAttribute>? attributes)
    {
        if (attributes?.FirstOrDefault(m => m.Name == "type")?.Value is not { } type)
        {
            return null;
        }

        switch (type)
        {
            case "json":
                var extension = Path.GetExtension(name).ToLowerInvariant();
                return extension == ".json" && !_context.Loaders.ContainsKey(extension) ? null : type;
            case "text" or "bytes":
                return type;
            case "css":
                return StyleSheetLoader;
            case AngularScripts.StyleType:
                return StyleTextLoader;
            default:
                var unknown = $"The type '{type}', which '{parent.FileName}' requests for '{name}', is not known.";
                Report(new BuildMessage(DiagnosticSeverity.Warning, unknown, parent.FileName), unknown);

                return null;
        }
    }

    /// <summary>Tells whether a WebAssembly module should be loaded, see
    /// <see cref="WasmModule"/>. Null if it is only about its location.</summary>
    private string? GetWasmLoader(Node parent, string name, string path, ReferenceOptions variant)
    {
        if (!path.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase) || parent.Type is ".css" or ".html")
        {
            return null;
        }

        if (name.Length > path.Length)
        {
            return name[(path.Length + 1)..].Split('&').Contains("init") ? WasmModule.InitLoader : null;
        }

        return variant.HasNames && !_context.Loaders.ContainsKey(".wasm") ? WasmModule.InstanceLoader : null;
    }

    /// <summary>
    /// Recognizes the parameters that ask for the content (<c>./a.svg?raw</c>) or the location
    /// (<c>./a.js?url</c>) of a file, instead of what it is otherwise used for.
    /// </summary>
    private static string? GetQueryLoader(Node parent, string name)
    {
        var index = name.IndexOf('?');

        if (index < 0 || parent.Type is ".css" or ".html")
        {
            return null;
        }

        var parameters = name[(index + 1)..].Split('&');
        return parameters.Contains("raw") ? "text" : parameters.Contains("url") ? "file" : null;
    }

    /// <summary>
    /// Handles a file that is referred to by its location. A script gets a bundle that runs
    /// on its own, wherever that is: apart from a worker nobody loads what else it needs.
    /// Pages and stylesheets are processed, too, and all other files are left as they are.
    /// </summary>
    private async Task<Node?> ProcessUrl(Node parent, string url, ReferenceKind kind)
    {
        if (CssReferences.IsForeign(url) || url.StartsWith('/'))
        {
            return null;
        }

        var (path, variant, inlineOverride) = ParseVariantQuery(CssWriter.SplitUrl(url).Path);

        if (path.Length == 0 || path.EndsWith('/') || path is "." or "..")
        {
            return null; // a folder
        }

        var file = CombinePath(parent.ParentDir, path);

        if (!File.Exists(file))
        {
            // Usually `./worker.js`, which is a `worker.ts` until it is compiled.
            var found = kind != ReferenceKind.Url || Helpers.GetType(Path.GetExtension(file)) == ".js" ? await ResolveFromFileSystem(file) : null;

            if (found is null)
            {
                if (!Directory.Exists(file))
                {
                    var missing = $"'{parent.FileName}' refers to '{url}', which does not exist. The URL is left as it is.";
                    Report(new BuildMessage(DiagnosticSeverity.Warning, missing, parent.FileName), missing);
                }

                return null;
            }

            file = found;
        }

        var type = Helpers.GetType(Path.GetExtension(file));

        if (type is ".js" or ".css" or ".html")
        {
            var module = await AddToBundle(null, file, new FileUsage { IsStandalone = type == ".js" });

            if (kind == ReferenceKind.ModuleScript)
            {
                module.IsModuleScript = true;
            }
            else if (kind == ReferenceKind.Script)
            {
                module.IsPlainScript = true;
            }

            parent.References.Add(module);
            return module;
        }

        var isPlain = type != ".json" && !_context.Loaders.ContainsKey(Path.GetExtension(file).ToLowerInvariant());
        var asset = await AddToBundle(parent.Host, file, new FileUsage(variant.Width, variant.Height, variant.Format, inlineOverride) { Loader = isPlain ? null : "file" });
        parent.Children.Add(asset);
        return asset;
    }

    private async Task<Node?> InnerProcess(Bundle? bundle, Node parent, string name, ReferenceOptions variant, bool isRequire = false)
    {
        if (variant.Kind != ReferenceKind.Content)
        {
            return await ProcessUrl(parent, name, variant.Kind);
        }

        if (name == DecoratorHelpers.ModuleName)
        {
            return await AddHelpers(bundle ?? parent.Host!, parent, name, "netpack-decorators.js", DecoratorHelpers.Code);
        }

        if (name == SyntaxHelpers.ModuleName)
        {
            return await AddHelpers(bundle ?? parent.Host!, parent, name, "netpack-syntax.js", SyntaxHelpers.Code);
        }

        if (name == AngularScripts.CompilerName)
        {
            // Not from the package that needs it, which may not be able to see it.
            return await AddHelpers(bundle ?? parent.Host!, parent, name, "netpack-angular.js", AngularScripts.CompilerCode);
        }

        if (AstroResources.Find(name, _pass is not null) is { } resource)
        {
            if (resource == "transitions.js")
            {
                var ignored = "View transitions are not supported, i.e. the browser loads each page as usual.";
                Report(new BuildMessage(DiagnosticSeverity.Warning, ignored, parent.FileName), $"{parent.FileName}: {ignored}");
            }

            return await AddHelpers(bundle ?? parent.Host!, parent, name, $"netpack-astro-{resource}", AstroResources.Read(resource));
        }

        if (AstroToken.TryParse(name, out var token))
        {
            return await AddToken(bundle, parent, token);
        }

        if (name == ComponentStyles && _componentStyles.TryGetValue(parent, out var styles))
        {
            return await AddComponentStyles(bundle ?? parent.Host!, parent, styles);
        }

        if (name == WasmModule.HelperName)
        {
            return await AddHelpers(bundle ?? parent.Host!, parent, name, "netpack-wasm.js", WasmModule.GetHelper(_context.Platform.IsExplicitBuiltin("node:fs")));
        }

        if (_context.Aliases.TryGetValue(name, out var alias))
        {
            return await InnerProcess(bundle, parent, alias, variant, isRequire);
        }

        // A name that is private to the package, see the `imports` field of its manifest.
        if (name.StartsWith('#') && parent.Type is not (".css" or ".html") && FindPackageRoot(parent.ParentDir) is { } packageRoot)
        {
            var dependency = await LoadDependency(Path.Combine(packageRoot, "package.json"), register: false);

            if (dependency.ResolveImport(name, _context.GetConditions(isRequire)) is { } target && target != name)
            {
                return await InnerProcess(bundle, parent, target, variant, isRequire);
            }
        }

        // The `browser` field object-map (web only): a package can swap a Node
        // implementation for a browser one, or stub a module out with `false`. It is
        // scoped to the importing package, so consult the package that owns `parent`.
        // Only bare specifiers are remapped here; relative-file remaps
        // (`"./node.js": "./browser.js"`) need the resolved path and are not yet
        // handled.
        if (bundle is not null && _context.Platform.UseBrowserField
            && !name.StartsWith('.') && !Path.IsPathRooted(name))
        {
            var over = await ResolveBrowserOverride(parent, name);
            if (over.Kind == Dependency.BrowserOverrideKind.Stub)
            {
                return await AddEmptyModule(bundle, parent);
            }
            if (over.Kind == Dependency.BrowserOverrideKind.Remap
                && over.Target is { } replacement && replacement != name)
            {
                return await InnerProcess(bundle, parent, replacement, variant, isRequire);
            }
        }

        // Searching a bag locks and copies it, so do not even start if there are none.
        if (!_context.Externals.IsEmpty && _context.Externals.Contains(name))
        {
            return AddExternalReference(parent, name, variant.Attributes, isLazy: bundle is null);
        }

        // Runtime built-ins carrying an explicit scheme (`node:fs`, `npm:`/`jsr:` on
        // Deno) are unambiguous — always provided by the runtime, kept external
        // verbatim. Bare core names (e.g. `fs`) are intentionally NOT handled here:
        // they are resolved locally first (a local module/package of the same name
        // wins) and only canonicalized to `node:` further down if nothing is found.
        if (_context.Platform.IsExplicitBuiltin(name))
        {
            return AddExternalReference(parent, name, variant.Attributes, isLazy: bundle is null);
        }

        if (name.StartsWith("//", StringComparison.Ordinal) || name.StartsWith("file:", StringComparison.Ordinal) || name.StartsWith("http:", StringComparison.Ordinal) || name.StartsWith("https:", StringComparison.Ordinal))
        {
            // ignore URLs
            return null;
        }

        if (parent.Type is ".css" or ".html")
        {
            if (CssReferences.IsForeign(name) || IsPublicFile(name))
            {
                return null;
            }

            // Different from a script, a name without `./` is relative as well.
            if (!name.StartsWith('.') && File.Exists(CombinePath(parent.ParentDir, ParseVariantQuery(name).Path)))
            {
                name = $"./{name}";
            }
            else if (parent.Type == ".css" && name.StartsWith('~'))
            {
                name = name[1..].TrimStart('/');
            }
        }

        if (_pass is not null && !name.StartsWith('.') && !Path.IsPathRooted(name))
        {
            var (isHandled, module) = await ProcessAstroPackage(bundle, parent, name, variant);

            if (isHandled)
            {
                return module;
            }
        }

        // With --packages=external, every bare (node_modules) import is kept
        // external — a relative or absolute path is still bundled as usual. A bare
        // Node core module is still canonicalized to the `node:` scheme.
        if (_context.ExternalPackages && !name.StartsWith('.') && !Path.IsPathRooted(name))
        {
            return AddExternalReference(parent, _context.Platform.BuiltinFallback(name) ?? name, variant.Attributes, isLazy: bundle is null);
        }

        // Split off a trailing `?...` query string (irrelevant for locating the
        // file itself) and, from it, any `width=`/`height=`/`format=` params —
        // this is how a JS/TS import requests an image variant, e.g.
        // `import img from './logo.png?width=200&height=100&format=webp'`. An
        // explicitly passed-in `variant` (from an HTML <img> width/height
        // attribute or a CSS background-size) wins if both are somehow present.
        var (path, queryVariant, inlineOverride) = ParseVariantQuery(name);
        var usage = new FileUsage(variant.Width ?? queryVariant.Width, variant.Height ?? queryVariant.Height, variant.Format ?? queryVariant.Format, inlineOverride)
        {
            Loader = GetLoader(parent, path, variant.Attributes) ?? GetQueryLoader(parent, name),
        };

        if (usage.Loader is null && GetWasmLoader(parent, name, path, variant) is { } wasm)
        {
            usage = usage with { Loader = wasm };
        }

        if (usage.Loader is null && GetAstroLoader(parent, name, path) is { } astro)
        {
            usage = usage with { Loader = astro };
        }

        try
        {
            var file = IsVirtual(path) ? path : await Resolve(parent.ParentDir, path, isRequire, canBeSibling: CanBeSibling(parent, path));

            // Relative-file browser remap (web): once a specifier resolves, the
            // owning package's `browser` map may swap that file for a browser one,
            // or stub it. Reuses the remap/stub handling above.
            if (bundle is not null && _context.Platform.UseBrowserField)
            {
                var fileOverride = await ResolveBrowserFileOverride(file);
                if (fileOverride.Kind == Dependency.BrowserOverrideKind.Stub)
                {
                    return await AddEmptyModule(bundle, parent);
                }
                if (fileOverride.Kind == Dependency.BrowserOverrideKind.Remap
                    && fileOverride.Target is { } remapped && remapped != file)
                {
                    return await InnerProcess(bundle, parent, remapped, variant, isRequire);
                }
            }

            bundle ??= FindHost(parent, file, usage);
            var module = await AddToBundle(bundle, file, usage);

            if (bundle is null)
            {
                parent.References.Add(module);
            }
            else
            {
                parent.Children.Add(module);
            }

            if (!isRequire && !path.StartsWith('.') && !Path.IsPathRooted(path))
            {
                _packageEntries.AddUser(parent, module);
            }

            return module;
        }
        catch (Exception err)
        {
            // Nothing resolved locally. Before giving up, try a TypeScript path
            // alias (tsconfig "paths", e.g. `@/*` -> `./src/*`) — loaded once per
            // build and only consulted here, on the unhappy path.
            var aliased = await ResolveViaTsConfigPaths(bundle, parent, path, usage);
            if (aliased is not null)
            {
                return aliased;
            }

            // A bare specifier that is a known runtime built-in (e.g. `fs` /
            // `path` / `test` on Node) is provided by the runtime — keep it
            // external, canonicalized to the `node:` scheme.
            var builtin = _context.Platform.BuiltinFallback(name);
            if (builtin is not null)
            {
                return AddExternalReference(parent, builtin, variant.Attributes, isLazy: bundle is null);
            }

            // An absolute URL in a page or stylesheet may as well be known to the server.
            var isOptional = variant.IsOptional || (parent.Type is ".css" or ".html" && name.StartsWith('/'));
            Report(
                new BuildMessage(isOptional ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error, err.Message, parent.FileName),
                $"failed to process '{parent.FileName}': {err.Message}");
            return null;
        }
    }

    /// <summary>
    /// Handles the <c>@import</c> of a stylesheet. The imported one becomes a part of the
    /// other one, so (apart from the watcher) nobody else needs to know about it.
    /// </summary>
    private Task<Node?> ProcessStyleImport(Bundle bundle, Node parent, string name) => Task.Run(async () =>
    {
        name = _context.Aliases.GetValueOrDefault(name) ?? name;

        if (CssReferences.IsForeign(name))
        {
            return null;
        }

        var file = await ResolveStyleSheet(parent.ParentDir, ParseVariantQuery(name).Path);

        if (file is not null)
        {
            return await AddToBundle(bundle, file);
        }

        if (!IsPublicFile(name))
        {
            var missing = $"Could not find the stylesheet '{name}'.";
            Report(
                new BuildMessage(name.StartsWith('/') ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error, missing, parent.FileName),
                $"failed to process '{parent.FileName}': {missing}");
        }

        return null;
    });

    private async Task<string?> ResolveStyleSheet(string dir, string name)
    {
        if (FindFile(CombinePath(dir, name)) is { } local)
        {
            return local;
        }

        if (name.StartsWith('.') || Path.IsPathRooted(name))
        {
            return null;
        }

        var (package, subpath) = SplitPackageSpecifier(name.TrimStart('~').TrimStart('/'));

        for (var owner = FindNodeModulesOwner(dir); owner is not null; owner = FindNodeModulesOwner(Directory.GetParent(owner)?.FullName))
        {
            var root = FindPackageLocation(owner, package);
            var packageJsonPath = CombinePath(root, "package.json");
            var dependency = File.Exists(packageJsonPath) ? await LoadDependency(packageJsonPath) : null;
            string?[] candidates =
            [
                dependency?.ResolveExport(subpath, ["style", .. _context.GetConditions(isRequire: false)]),
                subpath != "." ? CombinePath(root, subpath) : dependency?.Style,
            ];

            foreach (var candidate in candidates)
            {
                if (candidate is not null && FindFile(candidate) is { } file)
                {
                    return file;
                }
            }
        }

        return null;

        static string? FindFile(string path)
            => new[] { path, $"{path}.css", $"{path}.scss", $"{path}.sass", $"{path}.less" }
                .FirstOrDefault(m => Helpers.GetType(Path.GetExtension(m)) == ".css" && File.Exists(m));
    }

    /// <summary>Tells whether a URL leads to a file that is copied from <c>public/</c>, in
    /// which case it is right as it is.</summary>
    private bool IsPublicFile(string url)
        => url.StartsWith('/') && _publicDirectories.Keys.Any(m => File.Exists(CombinePath(m, ParseVariantQuery(CssWriter.SplitUrl(url).Path).Path[1..])));

    /// <summary>Image variant output formats accepted in a `?format=` query
    /// param — the same raster formats the image asset processor can reliably
    /// encode to. An unrecognized value is ignored (treated as if no format were
    /// requested) rather than failing the build.</summary>
    private static readonly HashSet<string> SupportedVariantFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "png", "jpg", "jpeg", "webp", "gif", "bmp",
    };

    /// <summary>
    /// Splits a trailing `?...` query string off a reference/import specifier
    /// and picks out `width`/`height`/`format` params for an on-the-fly image
    /// variant, and `inline` for a per-import inlining override. Any other
    /// query params are accepted and silently ignored (resolution only ever
    /// needs the part before the `?`).
    /// </summary>
    private static (string Path, (int? Width, int? Height, string? Format) Variant, int? InlineOverride) ParseVariantQuery(string name)
    {
        var index = name.IndexOf('?');

        if (index < 0)
        {
            return (name, default, null);
        }

        var path = name[..index];
        var query = name[(index + 1)..];
        int? width = null;
        int? height = null;
        string? format = null;
        int? inlineOverride = null;

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = parts[0];
            var value = parts.Length > 1 ? parts[1] : "";

            if (key == "width" && int.TryParse(value, out var w) && w > 0)
            {
                width = w;
            }
            else if (key == "height" && int.TryParse(value, out var h) && h > 0)
            {
                height = h;
            }
            else if (key == "format" && SupportedVariantFormats.Contains(value))
            {
                format = value.ToLowerInvariant();
            }
            else if (key == "inline")
            {
                inlineOverride = ParseInlineOverride(value);
            }
        }

        return (path, (width, height, format), inlineOverride);
    }

    /// <summary>
    /// Parses the value of a <c>?inline=</c> query parameter:
    /// <c>always</c> → 0 (force inline),
    /// <c>never</c> → -1 (block inline),
    /// a positive integer → threshold override in KB (converted to bytes).
    /// Anything else returns null (no override).
    /// </summary>
    private static int? ParseInlineOverride(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (value.Equals("always", StringComparison.OrdinalIgnoreCase))
        {
            return int.MaxValue;
        }

        if (value.Equals("never", StringComparison.OrdinalIgnoreCase))
        {
            return -1;
        }

        if (int.TryParse(value, out var kb) && kb > 0)
        {
            return kb * 1024;
        }

        return null;
    }

    private async Task ProcessAsset(Node current, byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var hash = await Hash.ComputeHash(stream);

        if (current.IsVariant)
        {
            // ComputeHash hashes the on-disk (pre-resize/pre-reencode) bytes,
            // which are identical for the original and every one of its
            // variants — fold the requested dimensions/format in so each
            // variant still gets its own hash, and therefore its own output
            // filename.
            hash = Hash.Short($"{hash}-w{current.VariantWidth}-h{current.VariantHeight}-f{current.VariantFormat}");
        }

        var asset = new Asset(current, current.Type, bytes, hash);

        // Hooks may prevent the output.
        if (_context.Assets.TryAdd(current, asset) && _output is not null && _context.Hooks is null && !Bundle.IsInlined(current, asset, _output))
        {
            asset.Prepare(_output);
        }
    }

    private async Task ProcessCodegen(Node current, byte[] bytes, Bundle bundle)
    {
        var content = await TranspileCodegen(current.FileName);
        var fragment = await ParseJsModule(bundle, current, content);
        _context.JsFragments.TryAdd(current, fragment);
    }

    private async Task ProcessJson(Node current, byte[] bytes, Bundle bundle)
    {
        if (bundle is JsBundle)
        {
            var content = DecodeText(bytes);
            var newContent = $"module.exports = ({content})";
            var ast = Parser.ParseModule(newContent, current.FileName, ParserOptions.ForFile(current.FileName));
            KeepProtoKeys(ast);
            var visitor = new JsVisitor(bundle, current, ProcessReference, GlobContext, ProcessRequire) { IsJson = true };
            var fragment = await visitor.FindChildren(ast);
            _context.JsFragments.TryAdd(current, fragment);
        }
        else
        {
            await ProcessAsset(current, bytes);
        }
    }

    /// <summary>
    /// In an object literal <c>"__proto__": x</c> sets the prototype, while it is just a
    /// name in JSON. A computed key has that meaning, too.
    /// </summary>
    private static void KeepProtoKeys(Syntax.Ast.SourceFile ast)
    {
        if (ast.Source?.Contains("__proto__", StringComparison.Ordinal) == true)
        {
            new ProtoKeyRewriter().Visit(ast);
        }
    }

    private sealed class ProtoKeyRewriter : Syntax.Ast.AstRewriter
    {
        protected override Syntax.Ast.Node Dispatch(Syntax.Ast.Node node)
        {
            if (node is Syntax.Ast.Property { Computed: false, Key: Syntax.Ast.StringLiteral { Value: "__proto__" } } property)
            {
                property.Computed = true;
            }

            return base.Dispatch(node);
        }
    }

    private async Task ProcessStyleSheet(Node current, byte[] bytes, Bundle bundle)
    {
        var enableSass = _context.Features.HasFlag(FeatureFlags.Sass);
        var enableLess = _context.Features.HasFlag(FeatureFlags.Less);
        var enablePostCss = _context.Features.HasFlag(FeatureFlags.PostCss);

        if (enableSass && (current.FileName.EndsWith(".scss") || current.FileName.EndsWith(".sass")))
        {
            using var istream = new MemoryStream(bytes);
            using var reader = new StreamReader(istream);
            var content = await reader.ReadToEndAsync();
            content = await TranspileSass(content, current.FileName);
            bytes = Encoding.UTF8.GetBytes(content);
        }

        if (enableLess && current.FileName.EndsWith(".less"))
        {
            using var istream = new MemoryStream(bytes);
            using var reader = new StreamReader(istream);
            var content = await reader.ReadToEndAsync();
            content = await TranspileLess(content, current.FileName);
            bytes = Encoding.UTF8.GetBytes(content);
        }

        // The text of a page consists of styles that have been processed already.
        if (enablePostCss && !IsVirtual(current.FileName))
        {
            using var istream = new MemoryStream(bytes);
            using var reader = new StreamReader(istream);
            var content = await reader.ReadToEndAsync();
            content = await TranspilePostCss(content, current.FileName);
            bytes = Encoding.UTF8.GetBytes(content);
        }

        using var stream = new MemoryStream(bytes);
        using var source = new StreamReader(stream);
        var css = await source.ReadToEndAsync();
        var (imports, start) = CssReferences.ReadImports(css);
        var sheet = CssWriter.Parse(css[start..]);
        var visitor = new CssVisitor(bundle, current, ProcessReference, ProcessStyleImport);
        var fragment = await visitor.FindChildren(sheet, imports);

        // Compute content hash for CSS fragments so render cache can detect changes.
        if (_context.Snapshot is not null || _context.RenderCache is not null)
        {
            stream.Position = 0;
            var cssHash = await Hash.ComputeHash(stream);
            fragment.ContentHash = cssHash;
            current.ContentHash = cssHash;
        }

        _context.CssFragments.TryAdd(current, fragment);
    }

    /// <summary>
    /// Compiles a Svelte component (.svelte) by handing it to the Svelte compiler
    /// over the Node bridge (<see cref="NodeJs"/>) — the same IPC used for Sass /
    /// LESS / PostCSS. Before that the preprocessors of the project are applied, if there
    /// are any, and types are removed. The compiler emits an ES module that imports Svelte's
    /// runtime (bundled normally), so the result is parsed like any other JavaScript module.
    /// Requires <c>svelte</c> to be installed in the project.
    /// </summary>
    private async Task ProcessSvelte(Node current, byte[] bytes, Bundle bundle)
    {
        string? content = DecodeText(bytes);
        var config = FindSvelteConfig();

        if (config is not null)
        {
            _context.WatchedFiles.TryAdd(config, true);
            content = (await RunSvelte("svelte-preprocess", current, content, config))?.Js;
        }

        // The styles are part of the script, unless somebody asks for files. If the
        // preprocessors failed that has been reported, and there is nothing to compile.
        var css = _context.HasDefaultCss && _pass is null ? "injected" : "external";
        var result = content is null ? null : await RunSvelte("svelte", current, SvelteScripts.EraseTypes(content), GetSvelteTarget(current), css, config ?? "");
        var source = result?.Js ?? "";

        if (!string.IsNullOrWhiteSpace(result?.Css))
        {
            _componentStyles[current] = result.Css;
            source = $"import \"{ComponentStyles}\";\n{source}";
        }

        if (_pass is { Kind: AstroPassKind.Server })
        {
            source = MarkSvelteComponent(source);
        }

        var fragment = await ParseJsModule(bundle, current, source);
        _context.JsFragments.TryAdd(current, fragment);
    }

    private async Task<SvelteCommandResult?> RunSvelte(string command, Node current, string content, params string[] args)
    {
        var response = await Transpile(command, current.FileName, [content, current.FileName, .. args]);
        var result = response.Deserialize(SourceGenerationContext.Default.SvelteCommandResult);

        foreach (var file in result?.Files ?? [])
        {
            _context.WatchedFiles.TryAdd(Path.GetFullPath(file, _context.Root), true);
        }

        return result;
    }

    /// <summary>What a component is compiled for. Those of the project can be replaced while the
    /// page is open.</summary>
    private string GetSvelteTarget(Node current)
        => !_context.Platform.HasDocument ? "server" : _devServer && !current.IsInPackage ? "hot" : "client";

    private string? FindSvelteConfig()
        => _svelteConfig ??= new[] { "js", "mjs", "cjs", "ts", "mts" }.Select(m => Path.Combine(_context.Root, $"svelte.config.{m}")).FirstOrDefault(File.Exists);

    private string? _svelteConfig;

    // How a component refers to its styles, if these are not part of the script.
    private const string ComponentStyles = "netpack:styles";

    private readonly ConcurrentDictionary<Node, string> _componentStyles = [];

    /// <summary>Adds the styles of a component as if it imported a stylesheet.</summary>
    private async Task<Node> AddComponentStyles(Bundle bundle, Node component, string css)
    {
        var bytes = Encoding.UTF8.GetBytes(css);
        // Outside of a site an Astro component writes its styles by itself.
        var loader = component.Extension == ".astro" && _pass is not { Kind: AstroPassKind.Server } ? StyleTextLoader : null;
        var node = new Node($"{component.FileName}.css", bytes.Length) { Loader = loader };
        _context.Modules.TryAdd($"{component.FileName}?styles", node);
        await ProcessStyleSheet(node, bytes, bundle);
        component.Children.Add(node);
        return node;
    }

    /// <summary>
    /// Compiles a Vue single-file component (.vue) into a virtual JavaScript module.
    /// AngleSharp splits the file into its top-level &lt;template&gt;, &lt;script&gt;
    /// and &lt;style&gt; blocks; <see cref="VueSfc"/> then assembles a module that
    /// exports the component (with the template attached as a string for Vue's
    /// runtime compiler, scoped styles applied, and CSS injected at runtime).
    /// Blocks carrying a <c>src</c> attribute are loaded from the referenced file.
    /// </summary>
    private async Task ProcessVue(Node current, byte[] bytes, Bundle bundle)
    {
        var text = DecodeText(bytes);
        using var document = ParseVue(text);

        // querySelectorAll does not descend into <template> content (it lives in a
        // separate fragment), so tags nested in the template are not seen as blocks.
        var templateEl = document.QuerySelector("template");
        var scriptEls = document.QuerySelectorAll("script").ToList();
        var styleEls = document.QuerySelectorAll("style").ToList();

        var setupEl = scriptEls.FirstOrDefault(s => s.HasAttribute("setup"));
        var classicEl = scriptEls.FirstOrDefault(s => !s.HasAttribute("setup"));

        var relative = Path.GetRelativePath(_context.Root, current.FileName).Replace('\\', '/');
        var scopeId = $"data-v-{Hash.Short(relative)}";

        var script = await ReadVueBlock(current, classicEl, isTemplate: false);
        var scriptSetup = await ReadVueBlock(current, setupEl, isTemplate: false);

        var styles = new List<VueStyleBlock>();
        var styleModules = new Dictionary<string, Dictionary<string, string>>();

        foreach (var styleEl in styleEls)
        {
            var css = await ReadVueBlock(current, styleEl, isTemplate: false) ?? "";
            css = await PreprocessVueStyle(css, current.FileName, styleEl.GetAttribute("lang"));
            var scoped = styleEl.HasAttribute("scoped");

            if (styleEl.GetAttribute("module") is { } moduleName)
            {
                // Several blocks may contribute to the same name.
                var name = moduleName.Length > 0 ? moduleName : "$style";
                var classes = styleModules.GetValueOrDefault(name) ?? (styleModules[name] = []);
                (var map, css) = CssModules.Rewrite(CssWriter.Parse(css), relative, hashClasses: true);

                foreach (var (original, hashed) in map)
                {
                    classes[original] = hashed;
                }
            }

            if (scoped && css.Length > 0)
            {
                css = ScopeVueStyle(css, $"[{scopeId}]");
            }

            styles.Add(new VueStyleBlock { Css = css, Scoped = scoped });
        }

        // Prefer build-time precompilation; fall back to the raw template string
        // (Vue's runtime compiler) for any construct outside the supported subset.
        var templateInfo = await ReadTemplateNodes(current, templateEl);
        string? templateMarkup = null;
        string? renderBody = null;
        IReadOnlyCollection<string> renderHelpers = [];
        IReadOnlyCollection<string> renderComponents = [];
        IReadOnlyCollection<string> renderDirectives = [];
        string? runtimeCompiler = null;

        if (templateInfo is { } info)
        {
            try
            {
                var render = VueTemplateCompiler.Compile(info.Nodes);
                renderBody = render.Body;
                renderHelpers = render.Helpers;
                renderComponents = render.Components;
                renderDirectives = render.Directives;
            }
            catch (VueTemplateException)
            {
                templateMarkup = info.Markup;
                (renderComponents, renderDirectives) = VueTemplateCompiler.FindReferences(info.Nodes);
                runtimeCompiler = await FindVueCompiler(current);
            }
        }

        var scopedCss = "";

        if (_pass is not null)
        {
            // The page has the styles, as it also has to look right without the script.
            scopedCss = string.Concat(styles.Select(m => $"{m.Css}\n"));
            styles = styles.ConvertAll(m => new VueStyleBlock { Css = "", Scoped = m.Scoped });
        }

        var descriptor = new VueDescriptor
        {
            Template = templateMarkup,
            RenderBody = renderBody,
            RenderHelpers = renderHelpers,
            RenderComponents = renderComponents,
            RenderDirectives = renderDirectives,
            RuntimeCompiler = runtimeCompiler,
            TemplateNames = setupEl?.GetAttribute("lang") is "ts" or "tsx" ? FindNames(templateInfo?.Markup ?? "") : null,
            StyleModules = styleModules,
            Script = script,
            ScriptSetup = scriptSetup,
            Styles = styles,
            RelativePath = relative,
            ScopeId = scopeId,
        };

        var source = "export default {};";
        var warnings = new List<VueSfcException>();

        try
        {
            source = VueSfc.Generate(descriptor, warnings);
        }
        catch (VueSfcException ex)
        {
            await ReportVue(DiagnosticSeverity.Error, ex);
        }

        foreach (var warning in warnings)
        {
            await ReportVue(DiagnosticSeverity.Warning, warning);
        }

        if (!string.IsNullOrWhiteSpace(scopedCss))
        {
            _componentStyles[current] = scopedCss;
            source = $"import \"{ComponentStyles}\";\n{source}";
        }

        var fragment = await ParseJsModule(bundle, current, source);
        _context.JsFragments.TryAdd(current, fragment);

        async Task ReportVue(DiagnosticSeverity severity, VueSfcException ex)
        {
            var element = ex.Script == scriptSetup ? setupEl : classicEl;
            var file = element?.GetAttribute("src") is { Length: > 0 } src ? await Resolve(current.ParentDir, src) : current.FileName;
            var content = file == current.FileName ? text : await File.ReadAllTextAsync(file);
            // The parser for HTML has made this of the line breaks, too.
            var before = content.ReplaceLineEndings("\n");
            var start = before.IndexOf(ex.Script.ReplaceLineEndings("\n"), StringComparison.Ordinal);
            before = before[..Math.Max(0, start)] + ex.Script[..ex.Offset];
            var message = new BuildMessage(severity, ex.Message, file, before.Count(m => m == '\n') + 1, before.Length - before.LastIndexOf('\n'));
            Report(message, message.ToString());
        }
    }

    /// <summary>
    /// Parses a single-file component as HTML, apart from the names of the attributes. These are
    /// usually lowercase, which would make <c>v-model:firstName</c> refer to another prop.
    /// </summary>
    private AngleSharp.Html.Dom.IHtmlDocument ParseVue(string text)
        => new AngleSharp.Html.Parser.HtmlParser(new() { IsPreservingAttributeNames = true }, _browser).ParseDocument(text);

    /// <summary>
    /// The usual build of Vue for bundlers does not have the compiler for templates. There is a
    /// second one that adds it to the same runtime. On Node it is always there. Null is returned
    /// if it is not up to the bundle to provide Vue.
    /// </summary>
    private async Task<string?> FindVueCompiler(Node current)
    {
        const string name = "vue/dist/vue.esm-bundler.js";
        var isBundled = _context.Platform.UseBrowserField && !_context.ExternalPackages && !_context.Externals.Contains("vue") && !_context.Shared.Contains("vue");
        return isBundled && await ResolveFromNodeModules(current.ParentDir, name) is not null ? name : null;
    }

    /// <summary>Lists everything in a template that could be the name of a variable. Tags and
    /// directives refer to one, too (<c>my-item</c> to <c>MyItem</c>).</summary>
    private static HashSet<string> FindNames(string template)
    {
        var names = new HashSet<string>();

        foreach (var match in Regex.EnumerateMatches(template, @"[\w$-]+"))
        {
            var name = template.Substring(match.Index, match.Length);
            names.Add(VueTemplateCompiler.Camelize(name));
            names.Add(VueTemplateCompiler.PascalName(name));
            names.UnionWith(name.Split('-')); // `a-b` is a subtraction as well
        }

        return names;
    }

    /// <summary>
    /// Returns the top-level DOM nodes of the <c>&lt;template&gt;</c> block (for
    /// build-time compilation) together with its serialized markup (for the runtime
    /// fallback). Honors a <c>src</c> attribute. Null when there is no template.
    /// </summary>
    private async Task<(IReadOnlyList<AngleSharp.Dom.INode> Nodes, string Markup)?> ReadTemplateNodes(
        Node current, AngleSharp.Dom.IElement? templateEl)
    {
        if (templateEl is null)
        {
            return null;
        }

        var src = templateEl.GetAttribute("src");

        if (!string.IsNullOrEmpty(src))
        {
            var path = await Resolve(current.ParentDir, src);
            var text = await File.ReadAllTextAsync(path);
            var body = ParseVue(text).Body;
            var nodes = body?.ChildNodes.ToList() ?? new List<AngleSharp.Dom.INode>();
            return (nodes, (body?.InnerHtml ?? text).Trim());
        }

        if (templateEl is AngleSharp.Html.Dom.IHtmlTemplateElement tpl)
        {
            return (tpl.Content.ChildNodes.ToList(), tpl.Content.ToHtml().Trim());
        }

        return (templateEl.ChildNodes.ToList(), templateEl.InnerHtml.Trim());
    }

    /// <summary>
    /// Returns the text of a single SFC block. A block with a <c>src</c> attribute
    /// is read from the referenced file (resolved relative to the .vue file);
    /// otherwise the inline content is used. Template content is serialized from the
    /// element's template fragment.
    /// </summary>
    private async Task<string?> ReadVueBlock(Node current, AngleSharp.Dom.IElement? element, bool isTemplate)
    {
        if (element is null)
        {
            return null;
        }

        var src = element.GetAttribute("src");

        if (!string.IsNullOrEmpty(src))
        {
            var path = await Resolve(current.ParentDir, src);
            var text = await File.ReadAllTextAsync(path);

            if (isTemplate)
            {
                using var s = new MemoryStream(Encoding.UTF8.GetBytes(text));
                var doc = await _browser.OpenAsync(res => res.Content(s));
                return (doc.Body?.InnerHtml ?? text).Trim();
            }

            return text.Trim();
        }

        if (isTemplate)
        {
            // The template element keeps its markup in a separate content fragment.
            var markup = element is AngleSharp.Html.Dom.IHtmlTemplateElement tpl
                ? tpl.Content.ToHtml()
                : element.InnerHtml;
            return markup.Trim();
        }

        return element.TextContent.Trim();
    }

    private async Task<string> PreprocessVueStyle(string css, string file, string? lang)
    {
        if (css.Length == 0)
        {
            return css;
        }

        if ((lang == "scss" || lang == "sass") && _context.Features.HasFlag(FeatureFlags.Sass))
        {
            return await TranspileSass(css, file);
        }

        if (lang == "less" && _context.Features.HasFlag(FeatureFlags.Less))
        {
            return await TranspileLess(css, file);
        }

        return css;
    }

    private string ScopeVueStyle(string css, string scopeAttribute)
        => CssModules.ApplyScope(CssWriter.Parse(css), scopeAttribute);

    private async Task<JsFragment> ParseJsModule(Bundle bundle, Node current, string content, string? contentHash = null, DecoratorOptions? decorators = null, bool canCache = true)
    {
        var options = ParserOptions.ForFile(current.FileName);
        var ast = Parser.ParseModule(content, current.FileName, options);
        _constants.Replace(ast, content);
        ReplaceModuleUrl(current, ast, content);
        _provided.Apply(ast, content);
        LowerDecorators(current, options, ast, decorators ?? _context.Decorators);
        LowerAutomaticJsx(current, content, ast);
        InjectJsxImport(current, content, options, ast);

        if (options.TypeScript && !_context.KeepUnusedImports)
        {
            var (factory, fragmentFactory) = GetJsxFactories(content, isTypeScript: true);
            Visitors.TypeImportEraser.Erase(ast, [GetRootName(factory ?? "React"), GetRootName(fragmentFactory ?? "React")]);
        }

        // An import that is only used there still counts as one of a value.
        CodeDropper.Drop(ast, content, _drop);

        if (_isOptimizing)
        {
            // The same applies here.
            DeadCodeRemover.Remove(ast);
        }

        SyntaxLowering.Lower(ast, _context.Target);
        ReportSyntaxErrors(current, ast);

        // Store parsed AST in cache for next rebuild.
        if (_buildCache is not null && canCache)
        {
            contentHash ??= ComputeContentHash(current.FileName, content);
            _buildCache.Put(current.FileName, contentHash, ast);
            ast = Syntax.Ast.AstCloner.Clone(ast);
        }

        var fragment = await ParseJsModuleFromAst(bundle, current, ast);
        ApplyJsxFactory(content, options.TypeScript, fragment);
        return fragment;
    }

    /// <summary>
    /// The parser makes the best of everything, so that a file is not lost because of
    /// something it does not know. If that was a mistake, the output is not going to work,
    /// and nothing but this tells why.
    /// </summary>
    private void ReportSyntaxErrors(Node current, Syntax.Ast.SourceFile ast)
    {
        var isKnown = ast.Diagnostics.Count > 0;

        foreach (var diagnostic in ast.Diagnostics)
        {
            var message = new BuildMessage(diagnostic.Severity, diagnostic.Message, current.FileName, diagnostic.Line, diagnostic.Column);

            if (_pass?.Site.IsReported(message) != true)
            {
                _context.AddMessage(message);
                isKnown = false;
            }
        }

        if (_quiet || isKnown || ast.Diagnostics.Count == 0)
        {
            return;
        }

        var more = ast.Diagnostics.Count - 1;
        var text = $"[netpack] {ast.Diagnostics[0].FormatWithSource(ast.Source, current.FileName).TrimStart()}";
        // In one piece, as files are processed in parallel.
        Console.Error.Write(more > 0 ? $"{text}   ... and {more} more issue(s){Environment.NewLine}" : text);
    }

    private async Task<JsFragment> ParseJsModuleFromAst(Bundle bundle, Node current, Syntax.Ast.SourceFile ast)
    {
        current.Host = bundle;
        ExpandGlobs(current, ast);
        var visitor = new JsVisitor(bundle, current, ProcessReference, GlobContext, ProcessRequire);
        var fragment = await visitor.FindChildren(ast);
        return fragment;
    }

    /// <summary>
    /// Records the CSS files that are imported from JavaScript, so they can be turned into
    /// virtual JS modules. An import that carries named/default bindings marks the
    /// CSS file as a CSS module (class names are hashed).
    ///
    /// This looks at the complete graph, starting from each bundle's entry point. While
    /// the graph is being built it is up to chance which bundle gets to a module first,
    /// and in which order files are found.
    /// </summary>
    private void RegisterCssImports()
    {
        if (_context.CssFragments.IsEmpty)
        {
            return;
        }

        var bundles = _context.Bundles.Values.OfType<JsBundle>()
            .OrderBy(m => m.IsStandalone)
            .ThenBy(m => m.Root.PostOrderIndex)
            .ThenBy(m => m.Name, StringComparer.Ordinal);

        foreach (var bundle in bundles)
        {
            var imports = FindCssImports(bundle.Root);

            if (imports.Count > 0 && !bundle.IsStandalone)
            {
                _context.CssPerBundleOrder[bundle] = imports;
            }

            foreach (var node in imports)
            {
                _context.CssImports.TryAdd(node, bundle);
                _context.CssImporterOrder.TryAdd(node, node.PostOrderIndex);
                var importers = _context.CssImportedByBundles.GetOrAdd(node, _ => []);

                // There is no document to which a worker could add the styles.
                if (!bundle.IsStandalone)
                {
                    importers.Add(bundle);
                }
            }
        }

        foreach (var fragment in _context.JsFragments.Values)
        {
            foreach (var (reference, node) in fragment.Replacements)
            {
                if (reference is Syntax.Ast.ImportDeclaration { Specifiers.Count: > 0 }
                    or Syntax.Ast.ExportNamedDeclaration { Specifiers.Count: > 0 }
                    or Syntax.Ast.ExportAllDeclaration
                    && node.Loader is null
                    && _context.CssImports.ContainsKey(node))
                {
                    _context.CssModuleNodes[node] = true;
                }
            }
        }
    }

    /// <summary>Lists the stylesheets that the modules reachable from the given one
    /// import, in the order of evaluation.</summary>
    private List<Node> FindCssImports(Node root)
    {
        var result = new List<Node>();
        var seen = new HashSet<Node> { root };
        var pending = new Stack<IEnumerator<Node>>();
        pending.Push(GetOrderedChildren(root).GetEnumerator());

        while (pending.TryPeek(out var children))
        {
            if (!children.MoveNext())
            {
                pending.Pop();
            }
            else if (seen.Add(children.Current))
            {
                var child = children.Current;

                if (_context.JsFragments.ContainsKey(child))
                {
                    pending.Push(GetOrderedChildren(child).GetEnumerator());
                }
                else if (_context.CssFragments.ContainsKey(child))
                {
                    result.Add(child);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Converts every CSS file imported from JavaScript into a virtual JS module:
    /// class selectors are hashed (for CSS modules), the CSS is set up for runtime
    /// injection, and the original→hashed class map is exported. Runs after the
    /// graph is built but before bundles are assembled.
    ///
    /// Shared CSS (imported by multiple entry points) is kept as separate CSS
    /// bundles, and CSS that the page links has a bundle anyway. In these cases there is
    /// nothing to inject.
    /// </summary>
    private async Task TransformCssModules(IDictionary<Node, string> sharedCss, CssSheets? sheets)
    {
        foreach (var (node, bundle) in _context.CssImports.OrderBy(kv => _context.CssImporterOrder[kv.Key]))
        {
            var relative = Path.GetRelativePath(_context.Root, node.FileName).Replace('\\', '/');
            var isModule = _context.CssModuleNodes.ContainsKey(node);
            var isShared = sharedCss.ContainsKey(node);
            var (css, references) = CssWriter.GetText(_context, node);
            var map = new Dictionary<string, string>();

            if (isModule)
            {
                (map, css) = CssModules.Rewrite(CssWriter.Parse(css), relative, hashClasses: true);

                sheets?.SetHashed(node, css, references, m => CssWriter.Parse(m));

                if (isShared)
                {
                    var urls = references.Select((m, i) => (m, i)).ToDictionary(m => CssWriter.GetReferenceName(m.i), m => m.m);
                    _context.CssFragments[bundle.Root] = new CssFragment(bundle.Root, CssWriter.Parse(css), urls)
                    {
                        ContentHash = Hash.OfContent(bundle.Name, css),
                    };
                }
            }

            // A linked stylesheet still has the original names.
            var isPresent = IsStyledByPages(node) || (sheets is not null ? !sheets.IsInjected(node) : isShared || (!isModule && IsLinkedByPages(node)));
            var source = node.Loader switch
            {
                StyleSheetLoader => CssModules.GenerateStyleSheet(css, references.Count),
                StyleTextLoader => CssModules.GenerateText(css, references.Count),
                _ => CssModules.GenerateModuleWithReferences(isPresent ? null : css, map, references.Count),
            };
            var ast = Parser.ParseModule(source, node.FileName, ParserOptions.ForFile("style.js"));
            var visitor = new JsVisitor(bundle, node, FindReference, GlobContext);
            _context.JsFragments.TryAdd(node, await visitor.FindChildren(ast));

            Task<Node?> FindReference(Bundle? host, Node parent, string name, ReferenceOptions variant)
                => Task.FromResult<Node?>(Enumerable.Range(0, references.Count).Where(i => CssWriter.GetReferenceName(i) == name).Select(i => references[i]).FirstOrDefault());
        }
    }

    /// <summary>Tells whether each page that gets to a stylesheet by means of its scripts
    /// also links it.</summary>
    private bool IsLinkedByPages(Node css)
    {
        if (!_context.Bundles.ContainsKey(css))
        {
            return false;
        }

        var pages = _context.HtmlFragments
            .Where(m => _context.CssImportedByBundles[css].Any(b => _context.GetPageModules(m.Key).Contains(b.Root)))
            .ToList();
        return pages.Count > 0 && pages.All(m => m.Value.Replacements.Values.Contains(css));
    }

    /// <summary>
    /// Detects ordering conflicts among CSS modules shared across multiple
    /// chunk groups and emits a warning for each unresolved pair.
    /// </summary>
    private void DetectCssOrderConflicts()
    {
        var conflicts = CssOrdering.DetectConflicts(_context);

        foreach (var conflict in conflicts)
        {
            var nameA = Path.GetFileName(conflict.ModuleA.FileName);
            var nameB = Path.GetFileName(conflict.ModuleB.FileName);

            Console.Error.WriteLine(
                "[netpack] warning: Conflicting CSS order between {0} and {1}. " +
                "These modules appear in different orders across chunk groups and the " +
                "output cascade may differ from source order.",
                nameA, nameB);
        }
    }

    /// <summary>
    /// Writes the computed CSS module order to stderr for diagnostic purposes.
    /// Activated when <c>NETPACK_DEBUG_CSS_ORDER=1</c>.
    /// </summary>
    public static void DebugCssOrder(BundlerContext context)
    {
        var ordered = CssOrdering.GetOrderedCssFiles(context);
        Console.Error.WriteLine("[netpack] CSS module order (by JS evaluation):");
        for (var i = 0; i < ordered.Count; i++)
        {
            Console.Error.WriteLine("  {0}: {1}", i + 1, ordered[i]);
        }
    }

    /// <summary>
    /// Resolves the JSX factory (and fragment factory) for a single module. A
    /// local <c>@jsx</c> / <c>@jsxFrag</c> pragma wins over the project-wide
    /// <c>tsconfig.json</c> setting (which only applies to TypeScript files),
    /// which in turn wins over the <c>React.createElement</c> default baked into
    /// <see cref="JsFragment"/>.
    /// </summary>
    private void ApplyJsxFactory(string content, bool isTypeScript, JsFragment fragment)
    {
        var (factory, fragmentFactory) = GetJsxFactories(content, isTypeScript);

        if (!string.IsNullOrEmpty(factory))
        {
            fragment.JsxFactory = factory;
        }

        if (!string.IsNullOrEmpty(fragmentFactory))
        {
            fragment.JsxFragmentFactory = fragmentFactory;
        }
    }

    private (string? Factory, string? FragmentFactory) GetJsxFactories(string content, bool isTypeScript)
    {
        var pragma = JsxPragma.Scan(content);
        var tsFactory = isTypeScript ? _context.JsxFactory : null;
        var tsFragmentFactory = isTypeScript ? _context.JsxFragmentFactory : null;
        return (pragma.Factory ?? tsFactory ?? _context.DefaultJsxFactory,
            pragma.FragmentFactory ?? tsFragmentFactory ?? _context.DefaultJsxFragmentFactory);
    }

    /// <summary>
    /// Provides the package of the automatic runtime, or null if the file uses a factory.
    /// What the file says about itself comes first, where a <c>@jsx</c> can only be meant
    /// for a factory.
    /// </summary>
    private string? GetJsxImportSource(string content)
    {
        var pragma = JsxPragma.Scan(content);
        return pragma switch
        {
            { Runtime: "classic" } => null,
            { ImportSource: { } source } => source,
            { Runtime: "automatic" } => _context.JsxImportSource ?? _context.DefaultJsxImportModule ?? "react",
            { Factory: not null } or { FragmentFactory: not null } => null,
            _ => _context.JsxImportSource,
        };
    }

    private void LowerDecorators(Node current, ParserOptions options, Syntax.Ast.SourceFile ast, DecoratorOptions decorators)
    {
        // Those of TypeScript do not exist in JavaScript.
        var isKnown = DecoratorLowering.Lower(ast, options.TypeScript ? decorators : default);

        if (!isKnown)
        {
            var ignored = $"The decorators for parameters in '{current.FileName}' are ignored, as they require the option 'experimentalDecorators' in the tsconfig.json.";
            Report(new BuildMessage(DiagnosticSeverity.Warning, ignored, current.FileName), ignored);
        }
    }

    /// <summary>Provides the module with the functions that lowered syntax relies on.</summary>
    private async Task<Node> AddHelpers(Bundle bundle, Node parent, string moduleName, string fileName, string code)
    {
        var name = Path.Combine(_context.Root, fileName);
        var node = await _reserved.GetOrAdd(moduleName, _ => new Lazy<Task<Node>>(async () =>
        {
            var node = new Node(name, code.Length);
            _context.JsFragments.TryAdd(node, await ParseJsModule(bundle, node, code));
            _context.Modules.TryAdd(moduleName, node);
            return node;
        })).Value;
        parent.Children.Add(node);
        return node;
    }

    private void LowerAutomaticJsx(Node current, string content, Syntax.Ast.SourceFile ast)
    {
        if (GetJsxImportSource(content) is { } source && JsxFinder.HasJsx(ast))
        {
            var fileName = _context.UsesJsxDevRuntime ? Path.GetRelativePath(_context.Root, current.FileName).Replace('\\', '/') : null;
            AutomaticJsx.Lower(ast, source, fileName);
        }
    }

    private static string GetRootName(string factory) => factory.Split('.', 2)[0];

    /// <summary>
    /// The runtime picked by default for a project without React (<c>Preact.h</c>) has to
    /// be imported in every file with JSX. Does that unless the file imports or declares
    /// it already.
    /// </summary>
    private void InjectJsxImport(Node current, string content, ParserOptions options, Syntax.Ast.SourceFile ast)
    {
        if (_context.DefaultJsxImportModule is not { Length: > 0 } module
            || _context.DefaultJsxImportIdentifier is not { Length: > 0 } name
            || !UsesDefaultJsxRuntime(JsxPragma.Scan(content), options.TypeScript)
            || !JsxFinder.HasJsx(ast))
        {
            return;
        }

        var names = new List<string>();

        foreach (var statement in ast.Body)
        {
            switch (statement)
            {
                case Syntax.Ast.ImportDeclaration import:
                    names.AddRange(import.Specifiers.Select(m => m.Local.Name));
                    break;
                case Syntax.Ast.ExportNamedDeclaration { Declaration: { } exported }:
                    AddDeclaredNames(exported);
                    break;
                default:
                    AddDeclaredNames(statement);
                    break;
            }
        }

        if (!names.Contains(name))
        {
            ast.Body.Insert(0, new Syntax.Ast.ImportDeclaration(
                [new Syntax.Ast.ImportNamespaceSpecifier(new Syntax.Ast.Identifier(name))],
                new Syntax.Ast.StringLiteral(module, module),
                typeOnly: false));
        }

        void AddDeclaredNames(Syntax.Ast.Node declaration)
        {
            switch (declaration)
            {
                case Syntax.Ast.VariableStatement variable:
                    foreach (var declarator in variable.Declarations)
                    {
                        Syntax.Ast.BindingNames.Collect(declarator.Id, names);
                    }
                    break;
                case Syntax.Ast.FunctionDeclaration { Id: { } id }:
                    names.Add(id.Name);
                    break;
                case Syntax.Ast.ClassDeclaration { Id: { } id }:
                    names.Add(id.Name);
                    break;
            }
        }
    }

    private bool UsesDefaultJsxRuntime(JsxPragma.Result pragma, bool isTypeScript)
        => pragma.Factory is null
            && pragma.FragmentFactory is null
            && (!isTypeScript || (string.IsNullOrEmpty(_context.JsxFactory) && string.IsNullOrEmpty(_context.JsxFragmentFactory)));

    /// <summary>Tells whether there is any JSX within a module.</summary>
    private sealed class JsxFinder : Syntax.Ast.AstRewriter
    {
        private bool _found;

        public static bool HasJsx(Syntax.Ast.SourceFile ast)
        {
            if (!ast.MayHaveJsx)
            {
                return false;
            }

            var finder = new JsxFinder();
            finder.Visit(ast);
            return finder._found;
        }

        protected override Syntax.Ast.Node VisitJsxElement(Syntax.Ast.JsxElement node)
        {
            _found = true;
            return node;
        }

        protected override Syntax.Ast.Node VisitJsxFragment(Syntax.Ast.JsxFragment node)
        {
            _found = true;
            return node;
        }
    }

    private async Task ProcessJavaScript(Node current, byte[] bytes, Bundle bundle)
    {
        await FireModuleAsync(_context.Hooks?.Compilation.BuildModule, current);

        try
        {
            await ProcessJavaScriptCore(current, bytes, bundle);
            await FireModuleAsync(_context.Hooks?.Compilation.SucceedModule, current);
        }
        catch (Exception error)
        {
            var hook = _context.Hooks?.Compilation.FailedModule;

            if (hook is { Count: > 0 })
            {
                await hook.CallAsync(new NetPack.Plugins.ModuleBuildContext
                {
                    BundlerContext = _context,
                    Module = current,
                    IsDevelopment = _devServer,
                    Error = error,
                });
            }

            throw;
        }
    }

    private async Task ProcessJavaScriptCore(Node current, byte[] bytes, Bundle bundle)
    {
        var content = DecodeText(bytes);

        // TypeScript is stripped natively by the parser (see ParserOptions.ForFile),
        // so .ts/.tsx no longer need an external `tsc` pass. The same goes for the
        // compile-time constants (--define), unless their names or values are not
        // JavaScript.
        var newContent = _constants.ReplaceText(content);

        // For a Solid project, JSX files are compiled by Solid's official transform
        // (babel-preset-solid) into fine-grained DOM/reactivity code before parsing —
        // Solid's JSX is not a `createElement`-style factory call, so netpack's own
        // JSX lowering must not run on it.
        var isSolid = _context.UseSolid && IsJsxFile(current);

        if (isSolid)
        {
            newContent = await CompileSolid(newContent, current);
        }

        // The same applies to runes, which do not only exist in components.
        if (SvelteScripts.HasRunes(current.FileName))
        {
            var script = current.Extension == ".ts" ? SvelteScripts.EraseScript(newContent) : newContent;
            newContent = await RunSvelte("svelte-module", current, script, GetSvelteTarget(current)) is { Js: { } compiled } ? compiled : "";
        }

        if (AngularScripts.HasCompilerAccess(current.FileName, newContent))
        {
            newContent = $"import \"{AngularScripts.CompilerName}\";{newContent}";
        }

        // Compute content hash for parse and codegen caches.
        // Solid-compiled files bypass both (their output is opaque), but not the other
        // modules of such a project.
        var wantHash = (_buildCache is not null || _context.CodegenCache is not null) && !isSolid;
        var contentHash = wantHash
            ? ComputeContentHash(current.FileName, newContent)
            : null;

        JsFragment? cachedFragment = null;

        if (_buildCache is not null && contentHash is not null)
        {
            if (_buildCache.Get(current.FileName, contentHash)?.Fragment is Syntax.Ast.SourceFile cachedAst)
            {
                ReportSyntaxErrors(current, cachedAst);
                // The cached tree has to stay as it is, for the next build.
                cachedFragment = await ParseJsModuleFromAst(bundle, current, Syntax.Ast.AstCloner.Clone(cachedAst));
                var options = ParserOptions.ForFile(current.FileName);
                ApplyJsxFactory(content, options.TypeScript, cachedFragment);

                // Reused unchanged from the previous build (watch/incremental).
                await FireModuleAsync(_context.Hooks?.Compilation.StillValidModule, current);
            }
        }

        // Done as late as possible, since nothing has to be compiled if the file did not change.
        var isAngular = cachedFragment is null && AngularScripts.HasDecorators(current.FileName, newContent);

        var isValid = true;

        if (isAngular)
        {
            (newContent, isValid) = await CompileAngular(newContent, current);
            // The next build has to report the mistakes again.
            contentHash = isValid ? contentHash : null;
        }

        var fragment = cachedFragment ?? await ParseJsModule(bundle, current, newContent, contentHash, isAngular ? _context.AngularDecorators : null, isValid);
        fragment.ContentHash = contentHash;
        current.ContentHash = contentHash;
        _context.JsFragments.TryAdd(current, fragment);

        // Record raw file hash in the build snapshot for cross-build comparison.
        if (_context.Snapshot is not null)
        {
            var absPath = Path.GetFullPath(Path.Combine(_context.Root, current.FileName));
            using var fs = File.OpenRead(absPath);
            var fileHash = await Hash.ComputeHash(fs);
            _context.Snapshot.Record(absPath, fileHash);
        }
    }

    // Besides the content it is only the compile-time constants, the provided globals, the way how JSX is
    // turned into code, and what gets dropped or removed as dead code, that affect parsing.
    // Platform, format, loaders, and conditions affect graph resolution, not the AST —
    // so they are not part of the key.
    private string ComputeContentHash(string filePath, string content)
        => Hash.OfContent(filePath, content, $"{_constants.GetKey(content)}{_provided.GetKey(content)}\0{_context.JsxImportSource}{(_context.UsesJsxDevRuntime ? "?dev" : "")}{_context.Decorators.GetHashKey()}{(int)_context.Target.Missing}{(_isOptimizing ? "?min" : "")}\0{(int)_drop}");

    /// <summary>
    /// Decodes a source file the way a <see cref="StreamReader"/> does — UTF-8 unless
    /// a byte order mark says otherwise — but in one go for the ubiquitous UTF-8 case.
    /// </summary>
    private static string DecodeText(byte[] bytes)
    {
        ReadOnlySpan<byte> span = bytes;

        // UTF-16 (LE/BE) or UTF-32 (LE/BE) mark: leave these to the reader.
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])
            || span.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])
            || span.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]))
        {
            using var reader = new StreamReader(new MemoryStream(bytes));
            return reader.ReadToEnd();
        }

        return Encoding.UTF8.GetString(span.StartsWith(Encoding.UTF8.Preamble) ? span[3..] : span);
    }

    /// <summary>True for a JSX-bearing source file (<c>.jsx</c>/<c>.tsx</c>).</summary>
    private static bool IsJsxFile(Node current)
    {
        var ext = current.Extension.ToLowerInvariant();
        return ext is ".jsx" or ".tsx";
    }

    /// <summary>
    /// Compiles a Solid JSX/TSX source with <c>babel-preset-solid</c> over the Node
    /// bridge (<see cref="NodeJs"/>) — the same IPC used for Sass/Svelte. The result
    /// is plain JavaScript (Solid's dom-expressions output, importing its runtime
    /// from <c>solid-js/web</c>), parsed like any other module. Requires
    /// <c>@babel/core</c> and <c>babel-preset-solid</c> to be installed.
    /// </summary>
    private async Task<string> CompileSolid(string content, Node current)
    {
        var target = !_context.Platform.HasDocument ? "server" : _context.SolidRefresh && !current.IsInPackage ? "hot" : "client";
        var response = await Transpile("solid", current.FileName, content, current.FileName, target, _context.IsHydratable ? "true" : "");
        var result = response.Deserialize(SourceGenerationContext.Default.SolidCommandResult);
        return result?.Js ?? "";
    }

    /// <summary>
    /// Prepares a file with components, services, etc. for Angular's JIT compiler, by means of
    /// the same transformation that the Angular CLI uses for it. The templates and stylesheets
    /// turn into imports. Requires <c>@angular/compiler-cli</c> to be installed.
    /// </summary>
    private async Task<(string Code, bool IsValid)> CompileAngular(string content, Node current)
    {
        var response = await Transpile("angular", current.FileName, content, current.FileName);
        var result = response.Deserialize(SourceGenerationContext.Default.AngularCommandResult);

        foreach (var error in result?.Errors ?? [])
        {
            Report(new BuildMessage(DiagnosticSeverity.Error, error.Text, current.FileName, error.Line, error.Column), $"{current.FileName}:{error.Line}:{error.Column}: {error.Text}");
        }

        return (result?.Js ?? "", result is { Js: not null, Errors: null or { Count: 0 } });
    }

    /// <summary>The <c>--loader</c> override for a node's extension, or null when
    /// the built-in handling applies.</summary>
    private string? ResolveLoader(Node current)
        => _context.Loaders.TryGetValue(current.Extension.ToLowerInvariant(), out var loader) ? loader : null;

    /// <summary>
    /// Processes a file according to an explicit <c>--loader</c>, overriding the
    /// extension-based default. JS-producing loaders (text/base64/dataurl/empty)
    /// only apply inside a JS bundle; elsewhere they fall back to emitting a file.
    /// </summary>
    private async Task ProcessWithLoader(string loader, Node current, byte[] bytes, Bundle bundle)
    {
        switch (loader)
        {
            case "js" or "jsx" or "ts" or "tsx":
                await ProcessJavaScript(current, bytes, bundle);
                break;
            case "json":
                await ProcessJson(current, bytes, bundle);
                break;
            case "css" or StyleSheetLoader or StyleTextLoader:
                await ProcessStyleSheet(current, bytes, bundle);
                break;
            case "text":
                await ProcessInlineModule(current, bytes, JsonString(Encoding.UTF8.GetString(bytes)), bundle);
                break;
            case "base64":
                await ProcessInlineModule(current, bytes, JsonString(Convert.ToBase64String(bytes)), bundle);
                break;
            case "dataurl":
                var dataUrl = ToDataUri(current.Extension, bytes);
                await ProcessInlineModule(current, bytes, JsonString(dataUrl), bundle);
                break;
            case "bytes":
                var encoded = JsonString(Convert.ToBase64String(bytes));
                await ProcessInlineModule(current, bytes, $"Uint8Array.from(atob({encoded}), c => c.charCodeAt(0))", bundle);
                break;
            case "empty":
                await ProcessInlineModule(current, bytes, "{}", bundle);
                break;
            case WasmModule.InitLoader or WasmModule.InstanceLoader:
                await ProcessWasm(loader, current, bytes, bundle);
                break;
            case AstroImageLoader:
                await ProcessAstroImage(current, bundle);
                break;
            case "file" or "copy" when _pass is { Kind: AstroPassKind.Server } && bundle is JsBundle:
                await ProcessInlineModule(current, bytes, JsonString(GetToken(current)), bundle);
                break;
            case "file" or "copy":
                await ProcessAsset(current, bytes);
                break;
            default:
                throw new InvalidOperationException($"Unknown loader '{loader}'. Available: js, jsx, ts, tsx, json, css, text, base64, dataurl, bytes, file, copy, empty.");
        }
    }

    /// <summary>
    /// Emits a synthetic JS module that loads a WebAssembly module. The file itself is an
    /// asset, which is imported by the former.
    /// </summary>
    private async Task ProcessWasm(string loader, Node current, byte[] bytes, Bundle bundle)
    {
        if (WasmModule.Parse(bytes) is not { } module)
        {
            var text = "The file is not a valid WebAssembly module.";
            Report(new BuildMessage(DiagnosticSeverity.Error, text, current.FileName), $"{current.FileName}: {text}");
            await ProcessInlineModule(current, bytes, "{}", bundle);
            return;
        }

        var query = current.InlineLimitOverride switch
        {
            null => "",
            int.MaxValue => "?inline=always",
            < 0 => "?inline=never",
            var limit => $"?inline={limit / 1024}",
        };
        var url = JsonString($"./{Path.GetFileName(current.FileName)}{query}");
        var code = loader == WasmModule.InitLoader ? WasmModule.GetInitCode(url) : module.GetInstanceCode(url, JsonString);
        _context.JsFragments.TryAdd(current, await ParseJsModule(bundle, current, code));
    }

    /// <summary>
    /// Emits a synthetic JS module whose default export is
    /// <paramref name="expression"/> (already valid JS source). Used by the
    /// text/base64/dataurl/empty loaders. Falls back to a plain asset when the
    /// importer isn't a JS bundle.
    /// </summary>
    private async Task ProcessInlineModule(Node current, byte[] bytes, string expression, Bundle bundle)
    {
        if (bundle is not JsBundle)
        {
            await ProcessAsset(current, bytes);
            return;
        }

        var newContent = $"export default ({expression})";
        var ast = Parser.ParseModule(newContent, current.FileName, ParserOptions.ForFile(current.FileName));
        var visitor = new JsVisitor(bundle, current, ProcessReference, GlobContext, ProcessRequire);
        var fragment = await visitor.FindChildren(ast);
        _context.JsFragments.TryAdd(current, fragment);
    }

    // Uses the source-generated type info (not the reflection-based overload) so
    // the AoT build stays trim/native-AoT safe.
    private static string JsonString(string value) => JsonSerializer.Serialize(value, SourceGenerationContext.Default.String);

    private async Task ProcessHtml(Node current, byte[] bytes, Bundle bundle)
    {
        using var stream = new MemoryStream(bytes);
        var tasks = new List<Task<Node?>>();
        var document = await _browser.OpenAsync(res => res.Content(stream));
        var elements = new List<AngleSharp.Dom.IElement>();
        await AddStaticAssets(current, Path.Combine(current.ParentDir, "public"));
        var visitor = new HtmlVisitor(bundle, current, ProcessReference, AddExternal);
        var fragment = await visitor.FindChildren(document);
        _context.HtmlFragments.TryAdd(current, fragment);
    }

    private async Task AddModuleFederationDependency(string name)
    {
        var path = await ResolveFromNodeModules(_context.Root, name);

        if (!string.IsNullOrEmpty(path))
        {
            _context.Aliases.TryAdd(name, "..."); //TODO virtual module here
            _context.Aliases.TryAdd($"shared:{name}", path);
        }
    }

    /// <summary>
    /// Reads a <c>federation.json</c> entry and dispatches on its <c>kind</c>:
    /// <c>module</c> (default) builds a Module Federation container; <c>native</c>
    /// builds a plain ESM native-federation remote.
    /// </summary>
    private async Task<Node> AddFederation(string entry)
    {
        var definition = await ModuleFederationHelpers.ReadFrom(entry);
        var kind = ModuleFederationHelpers.NormalizeKind(definition.Kind);

        return kind == "native"
            ? await AddNativeFederation(definition, entry)
            : await AddModuleFederation(definition, entry);
    }

    private async Task<Node> AddModuleFederation(ModuleFederation definition, string entry)
    {
        if (definition.Shared is not null && definition.Shared.Count > 0)
        {
            await Task.WhenAll(definition.Shared.Keys.Select(AddModuleFederationDependency));
        }

        var code = await ModuleFederationHelpers.CreateContainerCode(_context, definition);
        var fileName = Path.Combine(Path.GetDirectoryName(entry)!, definition.FileName);
        var node = new Node(fileName, code.Length);
        var bundle = CreateBundle(node, BundleFlags.Primary);
        _context.Modules.TryAdd(fileName, node);
        _context.Bundles.TryAdd(node, bundle);
        var fragment = await ParseJsModule(bundle, node, code);
        _context.JsFragments.TryAdd(node, fragment);
        return node;
    }

    /// <summary>
    /// Builds a native-federation remote. Shared dependencies are treated as
    /// externals (so every <c>import … from "&lt;dep&gt;"</c> stays a bare ESM
    /// import) and are additionally emitted as their own standalone ESM bundles;
    /// the generated remote entry is a plain ES module.
    /// </summary>
    private async Task<Node> AddNativeFederation(ModuleFederation definition, string entry)
    {
        var sharedNames = definition.Shared?.Keys.ToList() ?? [];

        foreach (var name in sharedNames)
        {
            AddExternal(name);

            if (!_context.Shared.Contains(name))
            {
                _context.Shared.Add(name);
            }
        }

        var code = ModuleFederationHelpers.CreateNativeContainerCode(definition);
        var fileName = Path.Combine(Path.GetDirectoryName(entry)!, definition.FileName);
        var node = new Node(fileName, code.Length);
        var bundle = CreateBundle(node, BundleFlags.Primary);
        _context.Modules.TryAdd(fileName, node);
        _context.Bundles.TryAdd(node, bundle);
        var fragment = await ParseJsModule(bundle, node, code);
        _context.JsFragments.TryAdd(node, fragment);

        // Emit each shared dependency as its own ESM file (host wires it up via an
        // import map). Bundling by resolved entry path gives it the dependency's
        // name (e.g. react.js) and keeps it separate from the bare "react" import.
        foreach (var name in sharedNames)
        {
            var path = await ResolveFromNodeModules(_context.Root, name);

            if (!string.IsNullOrEmpty(path))
            {
                await AddNewBundle(path);
            }
        }

        return node;
    }

    private void AddExternal(string name)
    {
        if (!_context.Externals.Contains(name))
        {
            _context.Externals.Add(name);
        }
    }

    private async Task AddStaticAssets(Node current, string publicDir)
    {
        if (Directory.Exists(publicDir))
        {
            _publicDirectories.TryAdd(publicDir, true);
            var files = Directory.GetFiles(publicDir, "*", SearchOption.AllDirectories);
            await Task.WhenAll(files.Select(file => AddStaticAsset(current, file, Path.GetRelativePath(publicDir, file).Replace('\\', '/'))));
        }
    }

    private async Task<Node> AddStaticAsset(Node parent, string fileName, string outputPath)
    {
        // Something may refer to the same file by its path. This is a different matter, as
        // it goes through the bundler then.
        var bytes = await File.ReadAllBytesAsync(fileName);
        var node = _context.Modules.GetOrAdd($"{fileName}?public", _ => new Node(fileName, bytes.Length));
        _context.Assets.TryAdd(node, new Asset(node, node.Type, bytes, staticPath: outputPath));
        parent.Children.Add(node);
        return node;
    }

    private Node AddExternalReference(Node parent, string name, IReadOnlyList<Syntax.Ast.ImportAttribute>? attributes, bool isLazy = false)
    {
        // An `import()` keeps them by itself.
        var key = isLazy || attributes is not { Count: > 0 } ? name : $"{name}?with={string.Join('&', attributes.Select(m => $"{m.Name}={m.Value}"))}";

        // GetOrAdd, so that concurrent importers agree on a single node.
        var node = _context.Modules.GetOrAdd(key, key => new Node(name, 0) { Attributes = key == name ? [] : attributes! });

        if (!_context.JsFragments.ContainsKey(node))
        {
            _context.JsFragments.TryAdd(node, JsExternalFragment.CreateFrom(node));
        }

        // An `import()` stays as it is. The bundle must not load the module by itself: it
        // may be needed later or never, or not even be there.
        if (!isLazy)
        {
            parent.Children.Add(node);
        }

        return node;
    }

    private Task<Node> AddNewBundle(string fileName) => AddToBundle(null, fileName);

    private async Task<Node> AddEntry(string fileName)
    {
        var node = await AddNewBundle(fileName);

        // If another entry point refers to it, it has been found before. In case of a mere
        // import it does not have a bundle yet.
        if (_context.Bundles.TryGetValue(node, out var bundle) || TryCreateBundle(node, BundleFlags.Primary, out bundle))
        {
            bundle.MarkAsEntry();
            _context.Bundles.TryAdd(node, bundle);
        }

        return node;
    }

    /// <summary>
    /// How a file is used by a reference to it. An image may be needed in a certain size and
    /// format, any file may have a loader of its own (see <see cref="Node.Loader"/>), and a
    /// script can be the start of something else (see <see cref="Node.IsStandalone"/>).
    /// </summary>
    private readonly record struct FileUsage(int? Width = null, int? Height = null, string? Format = null, int? InlineLimit = null)
    {
        public string? Loader { get; init; }

        public bool IsStandalone { get; init; }
    }

    /// <summary>
    /// The <see cref="BundlerContext.Modules"/> / in-flight <see cref="_reserved"/>
    /// key for a reference. A plain reference keys on its file path, same as
    /// always; everything else (e.g. distinct width/height) gets a distinct key so
    /// it becomes its own <see cref="Node"/> — and, later, its own resized
    /// <see cref="Asset"/> — instead of collapsing onto the original file's node.
    /// </summary>
    private static string GetModuleKey(string fileName, FileUsage usage)
        => usage == default
            ? fileName
            : $"{fileName}?w={usage.Width}&h={usage.Height}&f={usage.Format}&inline={usage.InlineLimit}&loader={usage.Loader}&standalone={usage.IsStandalone}";

    private async Task<Node> AddToBundle(Bundle? bundle, string fileName, FileUsage usage = default)
    {
        var key = GetModuleKey(fileName, usage);

        if (!_context.Modules.TryGetValue(key, out var node))
        {
            // GetOrAdd may build the Lazy wrapper more than once, but only one is
            // stored and only its .Value ever runs — so AddNewNodeToBundle executes
            // exactly once for this key, and every concurrent importer awaits the
            // same task and receives the same node. The work itself runs on the pool:
            // the Lazy holds a lock while its factory runs, so that must be brief.
            // Entries stay for the lifetime of the traversal; removing them would let
            // an importer that missed the module above build it a second time.
            var reserved = _reserved.GetOrAdd(key, _ => new Lazy<Task<Node>>(() => Task.Run(
                () => AddNewNodeToBundle(bundle, fileName, usage))));
            node = await reserved.Value;
        }

        return node;
    }

    private async Task<Node> AddNewNodeToBundle(Bundle? bundle, string fileName, FileUsage usage)
    {
        // Synchronous on purpose: this already runs on the pool, where the async variant
        // would only queue the same blocking read as yet another work item.
        var bytes = ReadVirtual(fileName) ?? SourceReader.ReadAllBytes(fileName);
        var node = new Node(fileName, bytes.Length, usage.Width, usage.Height, usage.Format, usage.InlineLimit)
        {
            Loader = usage.Loader,
            IsStandalone = usage.IsStandalone,
        };
        _context.Modules.TryAdd(GetModuleKey(fileName, usage), node);

        if (bundle is null)
        {
            var flags = usage.IsStandalone ? BundleFlags.Standalone : _context.Bundles.IsEmpty ? BundleFlags.Primary : BundleFlags.None;

            if (TryCreateBundle(node, flags, out var newBundle))
            {
                _context.Bundles.TryAdd(node, newBundle);
                bundle = newBundle;
            }
            else
            {
                await ProcessAsset(node, bytes);
                return node;
            }
        }

        if (node.Loader is not null)
        {
            await ProcessWithLoader(node.Loader, node, bytes, bundle);
            return node;
        }

        // Vue SFCs compile to JS (their extension maps to ".js"), so dispatch on the
        // raw extension before the type switch to route them through ProcessVue.
        if (node.Extension == ".vue")
        {
            await ProcessVue(node, bytes, bundle);
            return node;
        }

        // Same idea for Astro SFCs: ".astro" also maps to ".js" in ExtensionMap.
        if (node.Extension == ".astro")
        {
            await ProcessAstro(node, bytes, bundle);
            return node;
        }

        if (_pass is { Kind: AstroPassKind.Server } && bundle is JsBundle && await ProcessAstroContent(node, bytes, bundle))
        {
            return node;
        }

        // Svelte components are compiled by the Svelte compiler over the Node bridge.
        if (node.Extension == ".svelte")
        {
            await ProcessSvelte(node, bytes, bundle);
            return node;
        }

        // An explicit --loader for this extension overrides the built-in handling.
        var loader = ResolveLoader(node);

        if (loader is not null)
        {
            await ProcessWithLoader(loader, node, bytes, bundle);
            return node;
        }

        await (node.Type switch
        {
            ".js" => ProcessJavaScript(node, bytes, bundle),
            ".html" => ProcessHtml(node, bytes, bundle),
            ".css" => ProcessStyleSheet(node, bytes, bundle),
            ".json" => ProcessJson(node, bytes, bundle),
            ".codegen" => ProcessCodegen(node, bytes, bundle),
            _ => ProcessAsset(node, bytes),
        });

        return node;
    }

    /// <summary>
    /// Builds a metafile JSON container (esbuild-compatible) from the graph context
    /// and the list of emitted files. The manifest contains inputs (source modules
    /// with their dependencies), outputs (bundles/assets with byte sizes, entry-point
    /// flags, and cross-bundle references), and per-chunk and per-asset metadata.
    /// </summary>
    public static string BuildMetafile(BundlerContext context, IReadOnlyList<EmittedFile> emitted, NetPack.Json.AuditReport? audit = null, int inlineLimit = 0)
    {
        var root = Environment.CurrentDirectory;
        var container = new MetadataContainer
        {
            Inputs = [],
            Outputs = [],
            Audit = audit,
            Savings = NetPack.Graph.Savings.SavingsAnalyzer.Analyze(context, inlineLimit),
        };

        // Build a map from node to output file name for cross-references
        var nodeToOutput = new Dictionary<Node, string>();
        foreach (var bundle in context.Bundles.Values)
        {
            nodeToOutput[bundle.Root] = bundle.GetFileName();
        }

        // Build inputs section: every JS module with its imports
        foreach (var module in context.Modules.Values)
        {
            if (module.Type == ".js")
            {
                var path = Path.GetRelativePath(root, module.FileName);

                if (context.JsFragments.TryGetValue(module, out var fragment))
                {
                    var imports = new List<InputImportDefinition>();
                    foreach (var (astNode, resolvedNode) in fragment.Replacements)
                    {
                        var original = astNode switch
                        {
                            Syntax.Ast.ImportDeclaration import => import.Source.Value,
                            Syntax.Ast.ImportExpression dyn => (dyn.Source as Syntax.Ast.StringLiteral)?.Value ?? "",
                            Syntax.Ast.CallExpression call =>
                                call.Arguments.Count > 0 && call.Arguments[0] is Syntax.Ast.StringLiteral str
                                    ? str.Value : "",
                            Syntax.Ast.NewExpression url => (url.Arguments[0] as Syntax.Ast.StringLiteral)?.Value ?? "",
                            Syntax.Ast.ExportNamedDeclaration exp => exp.Source?.Value ?? "",
                            Syntax.Ast.ExportAllDeclaration expAll => expAll.Source.Value,
                            _ => "",
                        };

                        imports.Add(new InputImportDefinition
                        {
                            Kind = astNode switch
                            {
                                Syntax.Ast.ImportExpression => "dynamic-import",
                                Syntax.Ast.CallExpression => "require-call",
                                Syntax.Ast.NewExpression => "new-url",
                                _ => "import-statement",
                            },
                            Original = original,
                            Path = Path.GetRelativePath(root, resolvedNode.FileName),
                        });
                    }

                    container.Inputs[path] = new InputNode
                    {
                        Format = "esm",
                        Bytes = module.Bytes,
                        Imports = imports,
                    };
                }
            }
        }

        // Build outputs section: every bundle and asset
        var fileSizes = emitted.DistinctBy(e => e.Name).ToDictionary(e => e.Name, e => e.Size);

        foreach (var bundle in context.Bundles.Values)
        {
            var path = bundle.GetFileName();
            fileSizes.TryGetValue(path, out var fileSize);

            var items = bundle.Items.Where(m => m.Type == ".js" && !context.Assets.ContainsKey(m)).ToList();
            var total = Math.Max(1, items.Sum(m => m.Bytes));

            var inputs = new Dictionary<string, InputDefinition>();
            foreach (var item in items)
            {
                inputs[Path.GetRelativePath(root, item.FileName)] = new InputDefinition
                {
                    BytesInOutput = (int)(fileSize * item.Bytes / total),
                };
            }

            // Collect cross-bundle references (JS→CSS, shared deps)
            var imports = new List<OutputImportDefinition>();
            foreach (var item in bundle.Items)
            {
                foreach (var child in item.Children)
                {
                    if (child.Type == ".css" && nodeToOutput.TryGetValue(child, out var cssOutput))
                    {
                        imports.Add(new OutputImportDefinition
                        {
                            Kind = "import-statement",
                            Path = cssOutput,
                        });
                    }
                }
            }

            container.Outputs[path] = new OutputNode
            {
                Bytes = (int)fileSize,
                Exports = [],
                Imports = imports,
                Inputs = inputs,
                EntryPoint = bundle.IsPrimary ? path : null,
                Flags = bundle.IsPrimary ? "entry" : "shared",
            };
        }

        // Add non-bundle assets (images, fonts, etc.)
        foreach (var asset in context.Assets.Values)
        {
            var path = asset.GetFileName();
            // One from the public folder is left out if there is a bundle with that name.
            if (!fileSizes.TryGetValue(path, out var size) || container.Outputs.ContainsKey(path)) continue;

            container.Outputs[path] = new OutputNode
            {
                Bytes = (int)size,
                Exports = [],
                Imports = [],
                Inputs = [],
                EntryPoint = null,
                Flags = null,
            };
        }

        return System.Text.Json.JsonSerializer.Serialize(container, NetPack.Json.SourceGenerationContext.Default.MetadataContainer);
    }

    public void Dispose()
    {
        _njs.Dispose();
        ((IDisposable)_browser).Dispose();
    }
}
