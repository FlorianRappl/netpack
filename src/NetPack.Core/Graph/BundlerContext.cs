namespace NetPack.Graph;

using System.Collections.Concurrent;
using NetPack.Fragments;
using NetPack.Graph.Bundles;
using NetPack.Plugins;

public sealed class BundlerContext(string root, FeatureFlags features, ModuleIdMap? moduleIds = null)
{
    public string Root => root;

    public FeatureFlags Features => features;

    /// <summary>
    /// Build hooks registered for this build (from presets, and available to .NET
    /// plugins). Null when the build has no hooks — call sites gate on this and on
    /// each hook's tap count, so a hook-less build pays nothing.
    /// </summary>
    public BuildHooks? Hooks { get; set; }

    /// <summary>The target runtime, which decides the built-in modules that stay
    /// external and how dependency entry points are chosen. Defaults to the web.</summary>
    internal PlatformTarget Platform { get; set; } = new WebPlatform();

    /// <summary>
    /// Extra <c>exports</c> conditions requested with <c>--conditions</c>, layered
    /// on top of the platform's built-in set. They widen which conditional
    /// <c>exports</c> branches are eligible (custom conditions like
    /// <c>development</c> or a framework's own condition name).
    /// </summary>
    public IReadOnlyList<string> UserConditions { get; set; } = [];

    /// <summary>
    /// When true (<c>--packages=external</c>), every bare package import — anything
    /// resolved from <c>node_modules</c> rather than a relative/absolute path — is
    /// kept external instead of being bundled. Used to build a library or a Node
    /// app whose dependencies are installed separately.
    /// </summary>
    public bool ExternalPackages { get; set; }

    private IReadOnlyList<string>? _importConditions;
    private IReadOnlyList<string>? _requireConditions;

    /// <summary>
    /// Gets the condition names used when resolving a package's <c>exports</c> map: the
    /// user's (highest priority) followed by the platform defaults. As in Node, a package
    /// can have another file for <c>require</c>, which is what its callers count on: the
    /// one for <c>import</c> would provide them <c>{ default }</c>.
    /// </summary>
    internal IReadOnlyList<string> GetConditions(bool isRequire) => isRequire
        ? _requireConditions ??= [.. UserConditions, .. Platform.Conditions.Select(m => m == "import" ? "require" : m)]
        : _importConditions ??= [.. UserConditions, .. Platform.Conditions];

    /// <summary>
    /// True when React Fast Refresh instrumentation is enabled for this build
    /// (dev server + <c>react-refresh</c> resolvable).
    /// </summary>
    public bool ReactRefresh { get; set; }

    /// <summary>The bundled <c>react-refresh/runtime</c> module, when Fast Refresh
    /// is enabled.</summary>
    public Node? ReactRefreshRuntime { get; set; }

    /// <summary>
    /// Whether an import in TypeScript stays although nothing makes use of it, as requested
    /// by <c>verbatimModuleSyntax</c>. Otherwise it is taken for one of a type.
    /// </summary>
    internal bool KeepUnusedImports { get; set; }

    /// <summary>
    /// Project-wide JSX factory from <c>tsconfig.json</c>
    /// (<c>compilerOptions.jsxFactory</c>), applied to TypeScript source files
    /// unless a file overrides it with a local <c>@jsx</c> pragma. Null when no
    /// tsconfig is found or the option is unset.
    /// </summary>
    public string? JsxFactory { get; set; }

    /// <summary>What the output has to run in, see <c>--target</c>.</summary>
    public SyntaxTarget Target { get; set; } = SyntaxTarget.Latest;

    /// <summary>
    /// Project-wide JSX fragment factory from <c>tsconfig.json</c>
    /// (<c>compilerOptions.jsxFragmentFactory</c>). See <see cref="JsxFactory"/>.
    /// </summary>
    public string? JsxFragmentFactory { get; set; }

    /// <summary>Which kind of decorators the TypeScript files use.</summary>
    internal Visitors.DecoratorOptions Decorators { get; set; }

    /// <summary>
    /// The package whose <c>jsx-runtime</c> creates the elements, if the project uses the
    /// automatic runtime (<c>"jsx": "react-jsx"</c>) instead of a factory. Null otherwise.
    /// </summary>
    internal string? JsxImportSource { get; set; }

    /// <summary>Whether <c>jsx-dev-runtime</c> is used instead (<c>react-jsxdev</c>).</summary>
    internal bool UsesJsxDevRuntime { get; set; }

    /// <summary>
    /// Project-wide default JSX factory selected from dependency heuristics
    /// (e.g. Preact when <c>preact</c> is installed and <c>react</c> is not).
    /// Applied when neither a file-local pragma nor tsconfig override is set.
    /// </summary>
    public string? DefaultJsxFactory { get; set; }

    /// <summary>
    /// Fragment counterpart to <see cref="DefaultJsxFactory"/>.
    /// </summary>
    public string? DefaultJsxFragmentFactory { get; set; }

    /// <summary>
    /// Optional module specifier to auto-import for JSX files using the default
    /// runtime (for example, <c>preact</c> when using <c>Preact.h</c>).
    /// </summary>
    public string? DefaultJsxImportModule { get; set; }

    /// <summary>
    /// Local identifier name used for <see cref="DefaultJsxImportModule"/>.
    /// </summary>
    public string? DefaultJsxImportIdentifier { get; set; }

    /// <summary>
    /// When true, JSX files (<c>.jsx</c>/<c>.tsx</c>) are compiled with Solid's
    /// official transform (<c>babel-preset-solid</c>) over the Node bridge instead
    /// of netpack's <c>createElement</c>-style lowering — Solid's JSX is a
    /// fine-grained DOM/reactivity compilation, not a factory call. Selected when
    /// <c>solid-js</c> is a dependency and <c>react</c> is not.
    /// </summary>
    public bool UseSolid { get; set; }

    /// <summary>
    /// True when Solid components can take over the markup that was rendered on a server,
    /// or, for a build for the server, when their markup is made for that
    /// (<c>--hydratable</c>).
    /// </summary>
    public bool IsHydratable { get; set; }

    /// <summary>
    /// True when Solid components are replaced in place (dev server + <c>solid-refresh</c>
    /// resolvable).
    /// </summary>
    public bool SolidRefresh { get; set; }

    /// <summary>
    /// How the decorators of Angular are lowered. These are always the ones of TypeScript,
    /// even if the project does not mention it.
    /// </summary>
    internal Visitors.DecoratorOptions AngularDecorators { get; set; }

    private readonly ConcurrentQueue<BuildMessage> _messages = [];
    private volatile bool _hasErrors;

    /// <summary>The errors and warnings found so far, whether they were printed or not.</summary>
    public IReadOnlyList<BuildMessage> Messages => [.. _messages];

    /// <summary>Whether something is wrong with the project, i.e. the output would not work.</summary>
    public bool HasErrors => _hasErrors;

    internal void AddMessage(BuildMessage message)
    {
        _messages.Enqueue(message);
        _hasErrors |= message.Severity == NetPack.Syntax.DiagnosticSeverity.Error;
    }

    public ConcurrentDictionary<Node, Asset> Assets = [];

    public ConcurrentDictionary<Node, Bundle> Bundles = [];

    public ConcurrentBag<Dependency> Dependencies = [];

    public ConcurrentDictionary<string, Node> Modules = [];

    /// <summary>Files that have an influence on the result without being a module, e.g. the
    /// partials of a Sass stylesheet.</summary>
    internal ConcurrentDictionary<string, bool> WatchedFiles { get; } = [];

    /// <summary>
    /// The directories that have been searched for files, e.g. for <c>import.meta.glob</c>. A
    /// new file in one of them can be a part of the build, even if there was none before.
    /// </summary>
    internal ConcurrentDictionary<string, bool> WatchedDirectories { get; } = [];

    public ConcurrentDictionary<string, string> Aliases = [];

    /// <summary>
    /// Resolves the closest <c>tsconfig.json</c> path mapping for a given file's
    /// directory (per-directory, so a monorepo with many tsconfigs works), caching
    /// each parsed file. Consulted only as a resolution fallback for aliased
    /// specifiers (e.g. <c>@/components</c>).
    /// </summary>
    internal TsConfigResolver TsConfig { get; } = new();

    /// <summary>
    /// How imported stylesheets are referenced in the output (the <c>--css</c>
    /// option). Resolved from the entry kind once per build (see
    /// <see cref="Traverse"/>.<c>From</c>), so it is never <see cref="CssMode.Auto"/> here.
    /// </summary>
    public CssMode CssMode { get; set; } = CssMode.None;

    /// <summary>
    /// True if nobody asked for the <see cref="CssMode"/>. In this case an imported
    /// stylesheet is applied by the module that imports it, i.e. works without anybody's
    /// help, and is only written as a file if several scripts of a page need it.
    /// </summary>
    internal bool HasDefaultCss { get; set; } = true;

    /// <summary>The stylesheets that a page has to contain because of its scripts.</summary>
    internal ConcurrentDictionary<Node, List<Node>> PageStyles { get; } = [];

    /// <summary>
    /// Compile-time constant substitutions applied to JS/TS source before
    /// parsing (the <c>--define</c> option), e.g. <c>process.env.NODE_ENV</c> →
    /// <c>"production"</c>. Ordered longest-key-first so a more specific key
    /// (<c>process.env.NODE_ENV</c>) is replaced before a shorter overlapping one
    /// (<c>process</c>). Each value is the raw replacement text (already a valid
    /// JS expression, so string constants include their quotes).
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> Defines { get; set; } = [];

    /// <summary>
    /// Environment variables loaded from <c>.env</c> files, keyed by name
    /// (without the <c>VITE_</c> prefix). Used to replace
    /// <c>import.meta.env.X</c> references in JS/TS source.
    /// </summary>
    public IReadOnlyDictionary<string, string> EnvVars { get; set; } = new Dictionary<string, string>();

    /// <summary>
    /// Per-extension loader overrides (the <c>--loader</c> option), keyed by a
    /// lowercase extension including the leading dot (e.g. <c>.svg</c> →
    /// <c>text</c>). Decides how a file of that type is turned into a module or
    /// asset, overriding netpack's built-in handling.
    /// </summary>
    public IReadOnlyDictionary<string, string> Loaders { get; set; } = new Dictionary<string, string>();

    public ConcurrentBag<string> Externals = [];

    public ConcurrentBag<string> Shared = [];

    public ConcurrentDictionary<Node, HtmlFragment> HtmlFragments = [];

    /// <summary>The pages that were rendered by Astro.</summary>
    internal ConcurrentDictionary<Node, PageFragment> PageFragments { get; } = [];

    /// <summary>Where the output is going to be available, if nobody asked for something else
    /// (<c>--public-path</c>). A site has pages in several directories, so that a relative path
    /// does not do.</summary>
    internal string DefaultPublicPath { get; set; } = "";

    public ConcurrentDictionary<Node, JsFragment> JsFragments = [];

    public ConcurrentDictionary<Node, CssFragment> CssFragments = [];

    /// <summary>
    /// CSS files imported from a JS/TS module, mapped to the bundle that should
    /// own the generated virtual module. Such CSS nodes are converted into JS
    /// modules (runtime style injection + class-name exports) before bundling.
    /// </summary>
    public ConcurrentDictionary<Node, Bundle> CssImports = [];

    /// <summary>
    /// The subset of <see cref="CssImports"/> imported with named/default
    /// bindings, i.e. treated as CSS modules (class names are hashed).
    /// </summary>
    public ConcurrentDictionary<Node, bool> CssModuleNodes = [];

    /// <summary>
    /// Tracks which bundles import each CSS file. Used for CSS code splitting
    /// to determine which CSS files are shared across multiple entry points.
    /// Key: CSS node, Value: set of bundles that import this CSS file.
    /// </summary>
    public ConcurrentDictionary<Node, HashSet<Bundle>> CssImportedByBundles = [];

    /// <summary>
    /// Maps a CSS node to its post-order index. Used for deterministic CSS
    /// ordering: CSS files are sorted by their position in the JS evaluation
    /// order so that the cascade matches runtime execution.
    /// </summary>
    public ConcurrentDictionary<Node, int> CssImporterOrder = [];

    /// <summary>
    /// Per-bundle ordered lists of the CSS files that are imported by the modules
    /// reachable from the bundle's entry point. Each bundle's list reflects the
    /// order of evaluation within that entry.
    /// </summary>
    public ConcurrentDictionary<Bundle, List<Node>> CssPerBundleOrder = [];

    /// <summary>
    /// Returns the set of bundles that import a given CSS node for split-chunk
    /// detection and conflict analysis.
    /// </summary>
    internal HashSet<Bundle>? CssImportingBundles(Node cssNode)
        => CssImportedByBundles.TryGetValue(cssNode, out var bundles) ? bundles : null;

    private readonly ConcurrentDictionary<Node, HashSet<Node>> _pageModules = [];

    /// <summary>
    /// Returns everything that a page may load, i.e. its scripts with all that they import
    /// or load on demand, but not what is behind a link to another page.
    /// </summary>
    internal IReadOnlySet<Node> GetPageModules(Node page) => _pageModules.GetOrAdd(page, _ =>
    {
        var modules = new HashSet<Node>();
        var pending = new Stack<Node>(page.References.Concat(page.Children));

        while (pending.TryPop(out var node))
        {
            if (node.Type != ".html" && !node.IsStandalone && modules.Add(node))
            {
                foreach (var next in node.References.Concat(node.Children))
                {
                    pending.Push(next);
                }
            }
        }

        return modules;
    });

    /// <summary>
    /// The printed (pre-mangle) source of each module's factory, keyed by module
    /// id. Populated during a reloading build so the dev server can diff modules
    /// between compiles and push hot updates. Fresh per compile.
    /// </summary>
    public ConcurrentDictionary<int, string> ModuleFactories = [];

    /// <summary>
    /// Optional codegen cache. When set, the <c>JsxToJavaScriptTranspiler</c>
    /// caches lowered module bodies, skipping the <c>Visit()</c> traversal for
    /// unchanged modules during warm rebuilds.
    /// Requires a stable <see cref="ModuleIdMap"/> across rebuilds.
    /// </summary>
    public CodegenCache? CodegenCache { get; set; }

    /// <summary>
    /// Optional render cache. When set, the final rendered bytes of a JavaScript
    /// bundle are kept, skipping the render pipeline for unchanged chunks.
    /// </summary>
    public RenderCache? RenderCache { get; set; }

    /// <summary>
    /// Optional pass context. Tracks which incremental passes have been
    /// executed and what artifacts they produced, enabling artifact recovery.
    /// </summary>
    public PassContext? PassContext { get; set; }

    /// <summary>
    /// Optional build snapshot. Records every module processed during a build
    /// (file path → content hash) for cross-build change detection.
    /// </summary>
    public BuildSnapshot? Snapshot { get; set; }

    /// <summary>
    /// Optional split-chunks configuration from <c>netpack.json</c> or
    /// <c>--split-chunks</c>, controlling how shared modules are grouped into
    /// cache-friendly chunks.
    /// </summary>
    public NetPack.Config.SplitChunksConfig? SplitChunks { get; set; }

    private readonly ModuleIdMap _moduleIds = moduleIds ?? new ModuleIdMap();

    private readonly object _usageLock = new();
    private Dictionary<Node, NetPack.Syntax.Optimizer.UsedExports>? _exportUsage;

    /// <summary>
    /// Returns which exports of <paramref name="node"/> the program uses, for
    /// tree-shaking. Computed once for the whole graph and cached. Unknown
    /// modules fall back to "everything used" (safe).
    /// </summary>
    public NetPack.Syntax.Optimizer.UsedExports GetUsedExports(Node node)
    {
        if (_exportUsage is null)
        {
            lock (_usageLock)
            {
                _exportUsage ??= ExportUsage.Compute(this);
            }
        }
        return _exportUsage.TryGetValue(node, out var used)
            ? used
            : NetPack.Syntax.Optimizer.UsedExports.Everything();
    }

    /// <summary>
    /// How the modules refer to each other, which decides how their imports and exports
    /// are written. Computed when the first bundle is rendered.
    /// </summary>
    internal NetPack.Graph.Bundles.ModuleLinks Links
    {
        get
        {
            lock (_usageLock)
            {
                return _links ??= NetPack.Graph.Bundles.ModuleLinks.Compute(this);
            }
        }
    }

    /// <summary>To be called when modules were changed (e.g. by tree shaking).</summary>
    internal void ResetLinks() => _links = null;

    private NetPack.Graph.Bundles.ModuleLinks? _links;

    /// <summary>
    /// Returns a compact, stable integer id for a module node, keyed by file
    /// name. Shared across every bundle (the context is shared) and — when the
    /// dev server passes a persistent <see cref="ModuleIdMap"/> — stable across
    /// recompiles so hot updates can address a loaded module by id.
    /// </summary>
    public int GetModuleId(Node node) => _moduleIds.Get(node.Key);
}
