namespace NetPack.Commands;

using System.Net;
using System.Text;
using CommandLine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using NetPack.Graph;
using NetPack.Graph.Writers;
using NetPack.Plugins;
using NetPack.Server;

[Verb("serve", HelpText = "Serves the bundled code starting at the given entry point.")]
public class ServeCommand : ICommand
{
    private const string ReloadMessage = "event: reload\ndata: {}\n\n";

    private readonly FileExtensionContentTypeProvider provider = new();
    private readonly DirectoryListingCache _resolutionCache = new();

    // Kept alive across recompiles so module ids stay stable — a precondition
    // for addressing an already loaded module during a hot update.
    private readonly ModuleIdMap _moduleIds = new();

    // Kept alive across recompiles for warm rebuild cache hits.
    private readonly BuildCache _buildCache = new();
    private readonly CodegenCache _codegenCache = new();
    private readonly RenderCache _renderCache = new();
    private readonly PassContext _passContext = new();

    // The previous compile's per-module factory sources, used to diff.
    private Dictionary<int, string> _factories = new();

    // What is wrong with the project, shown as long as there is nothing else to show.
    private IReadOnlyList<BuildMessage> _errors = [];

    /// <summary>The names of the pages among the entry points, in the given order.</summary>
    private IReadOnlyList<string> _pages = [];

    /// <summary>The path under which a site with several pages is available. Null for everything
    /// else, e.g. an application.</summary>
    private string? _siteBase;

    // The current server-sent-event payload consumed by the browser client.
    private volatile string _hmrMessage = ReloadMessage;

    [Value(0, HelpText = "The entry point files where the bundler should start.")]
    public IEnumerable<string> FilePaths { get; set; } = [];

    [Option("host", Default = "localhost", HelpText = "The host to bind to. Use 0.0.0.0 to make the server available in the network.")]
    public string Host { get; set; } = "localhost";

    [Option("certfile", HelpText = "The certificate (PEM) to serve via HTTPS, e.g. created by mkcert.")]
    public string? CertFile { get; set; }

    [Option("keyfile", HelpText = "The private key (PEM) of the certificate, if it is not part of that file.")]
    public string? KeyFile { get; set; }

    [Option("port", Default = 1234, HelpText = "The port where the development server should be running.")]
    public int Port { get; set; } = 1234;

    [Option("proxy", HelpText = "Forward requests to another server, e.g. --proxy /api=http://localhost:5000.")]
    public IEnumerable<string> Proxy { get; set; } = [];

    [Option("minify", Default = false, HelpText = "Indicates if the generated files should be optimized for file size.")]
    public bool Minify { get; set; } = false;

    [Option("external", HelpText = "Indicates if an import should be treated as an external.")]
    public IEnumerable<string> Externals { get; set; } = [];

    [Option("shared", HelpText = "Indicates if a dependency should be shared.")]
    public IEnumerable<string> Shared { get; set; } = [];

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

    [Option("loader", HelpText = "Override how a file extension is handled, e.g. --loader .svg=text.")]
    public IEnumerable<string> Loader { get; set; } = [];

    [Option("banner", Default = "", HelpText = "Text placed on top of the entry JS bundle, followed by a newline, e.g. --banner \"// (c) 2026 Acme\". Empty by default.")]
    public string Banner { get; set; } = "";

    [Option("target", HelpText = "What the output has to run in, e.g. es2020 or chrome100,safari15. Newer syntax is replaced; missing functions are not added. Default: esnext, i.e. no change.")]
    public IEnumerable<string> Target { get; set; } = [];

    [Option("licenses", Default = "skip", HelpText = "Third-party license handling: skip (default), preamble, json, or spdx.")]
    public string Licenses { get; set; } = "skip";

    [Option("css", Default = "auto", HelpText = "How imported CSS is referenced: auto (default), link, style, none, or export.")]
    public string Css { get; set; } = "auto";

    [Option("clear-screen", Default = false, HelpText = "Clear the terminal on rebuild.")]
    public bool ClearScreen { get; set; } = false;

    [Option("preload", Default = true, HelpText = "Emit <link rel=\"modulepreload\"> for shared JS bundles (use --no-preload to disable).")]
    public bool Preload { get; set; } = true;

    [Option("no-preload", HelpText = "Do not emit <link rel=\"modulepreload\">.")]
    public bool NoPreload { get; set; } = false;

    [Option("inline-limit", Default = 0, HelpText = "Maximum size in bytes to inline assets as data URIs instead of emitting files (0 = disabled).")]
    public int InlineLimit { get; set; } = 0;

    [Option("watch-delay", Default = 200, HelpText = "Debounce delay in milliseconds for watch mode (default 200).")]
    public int WatchDelay { get; set; } = 200;

    [Option("split-chunks", HelpText = "splitChunks configuration as JSON.")]
    public string? SplitChunksJson { get; set; }

    private async Task<(MemoryResultWriter Writer, Dictionary<int, string> Factories, HashSet<string> Scripts)> Compile(RunHooks hooks)
    {
        var files = BundleCommand.GetEntries(FilePaths);
        var defines = BundleCommand.ParseKeyValues(Define, "define");
        var aliases = BundleCommand.ParseKeyValues(Alias, "alias");
        var loaders = BundleCommand.ParseKeyValues(Loader, "loader");
        Console.WriteLine("[netpack] Starting build ...");
        using var graph = await Traverse.From(files[0], Externals, Shared, _moduleIds, devServer: true, defines: defines, envVars: EnvLoader.LoadExpressions(Environment.CurrentDirectory), aliases: aliases, loaders: loaders, directoryFiles: _resolutionCache, buildCache: _buildCache, codegenCache: _codegenCache, renderCache: _renderCache, passContext: _passContext, splitChunks: BundleCommand.ParseSplitChunks(SplitChunksJson), hookModules: PresetArgs.Hooks, cssMode: BundleCommand.ParseCssMode(Css), target: BundleCommand.ParseTarget(Target), provide: BundleCommand.ParseKeyValues(Provide, "provide"), drop: BundleCommand.ParseDrop(Drop), isOptimizing: Minify, otherEntries: files.Skip(1), hydratable: Hydratable, frameworks: BundleCommand.ParseFrameworks(Frameworks));
        var compilation = new MemoryResultWriter(graph.Context);

        if (compilation.HasFailed)
        {
            _errors = graph.Context.Messages;
            await hooks.Fail(new BuildFailedException(_errors));
            return (compilation, [], []);
        }

        var options = new OutputOptions
        {
            IsOptimizing = Minify,
            IsReloading = true,
            SourceMaps = SourceMapMode.Linked,
            Banner = Banner,
            Licenses = BundleCommand.ParseLicenses(Licenses),
            EnableModulePreload = Preload && !NoPreload,
            InlineLimit = InlineLimit,
        };
        await compilation.WriteOut(options);
        _siteBase = graph.Context.DefaultPublicPath is { Length: > 0 } siteBase ? siteBase : null;
        _pages = [.. files
            .Select(m => graph.Context.Bundles.Values.FirstOrDefault(n => n.IsPrimary && n.Type == ".html" && n.Name == Path.GetFullPath(m))?.GetFileName())
            .OfType<string>()];
        var factories = new Dictionary<int, string>(graph.Context.ModuleFactories);
        Console.WriteLine("[netpack] Everything bundled!");
        return (compilation, factories, graph.Context.Bundles.Values.Where(m => m.IsStandalone).Select(m => m.GetFileName()).ToHashSet());
    }

    /// <summary>
    /// Diffs the freshly compiled module factories against the previous compile
    /// and produces the SSE payload: a granular <c>update</c> when only module
    /// bodies changed, otherwise a full <c>reload</c> (a module was removed or the
    /// page, a stylesheet or an asset changed).
    /// </summary>
    private string ComputeMessage(Dictionary<int, string> factories, IReadOnlySet<string> scripts, MemoryResultWriter before, MemoryResultWriter after)
    {
        var updates = new List<KeyValuePair<int, string>>();
        foreach (var entry in factories)
        {
            if (!_factories.TryGetValue(entry.Key, out var previous) || previous != entry.Value)
            {
                updates.Add(entry);
            }
        }

        var removed = false;
        foreach (var id in _factories.Keys)
        {
            if (!factories.ContainsKey(id))
            {
                removed = true;
                break;
            }
        }

        _factories = factories;

        if (removed || updates.Count == 0 || !HasSameFiles(before, after, scripts))
        {
            return ReloadMessage;
        }

        var sb = new StringBuilder();
        sb.Append("event: update\ndata: {\"m\":[");
        for (var i = 0; i < updates.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"i\":").Append(updates[i].Key).Append(",\"c\":\"").Append(JsonEscape(updates[i].Value)).Append("\"}");
        }
        sb.Append("]}\n\n");
        return sb.ToString();
    }

    /// <summary>Compares everything but the scripts, which are updated in place. That does not
    /// work for workers, whose scripts are given by <paramref name="scripts"/>.</summary>
    private static bool HasSameFiles(MemoryResultWriter before, MemoryResultWriter after, IReadOnlySet<string> scripts)
    {
        static bool IsScript(string name) => name.EndsWith(".js", StringComparison.Ordinal) || name.EndsWith(".js.map", StringComparison.Ordinal);

        // A file that is gone does not matter, as nothing refers to it anymore.
        return after.GetFileNames().Where(name => !IsScript(name) || scripts.Contains(name)).All(name =>
            before.GetFile(name) is { } content && content.AsSpan().SequenceEqual(after.GetFile(name)));
    }

    private static string JsonEscape(string value)
    {
        var sb = new StringBuilder(value.Length + 16);
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    public async Task Run()
    {
        var files = BundleCommand.GetEntries(FilePaths);

        var proxy = new DevProxy(BundleCommand.ParseKeyValues(Proxy, "proxy"));
        await using var hooks = RunHooks.For(files[0], PresetArgs.Hooks, isDevelopment: true, isWatching: true);
        using var interruption = new Interruption();
        var address = new ServerAddress(Host, Port, CertFile, KeyFile);
        var initial = await hooks.Track(() => Compile(hooks));
        _factories = initial.Factories;

        if (initial.Writer.HasFailed)
        {
            Console.Error.WriteLine("[netpack] Build failed: The project has errors.");
        }

        using var watcher = new FileWatcher<MemoryResultWriter>(initial.Writer, WatchDelay, invalidateDirectory: _resolutionCache.Invalidate);

        var app = LiveServer.Create(address, watcher, () => _hmrMessage);
        proxy.Install(app);

        app.MapGet("/", () =>
        {
            if (watcher.Result.HasFailed)
            {
                return ShowErrors();
            }

            if (_siteBase is not null)
            {
                return ShowSite(watcher.Result, "/", _siteBase);
            }

            var content = GetPage(watcher.Result, "");

            if (content is null)
            {
                // 404
                return Results.NotFound();
            }
            
            return Results.Bytes(content, "text/html");
        });

        app.MapGet("/{*file}", (string file) =>
        {
            if (watcher.Result.HasFailed)
            {
                return ShowErrors();
            }

            if (_siteBase is not null)
            {
                return ShowSite(watcher.Result, $"/{file}", _siteBase);
            }

            var original = watcher.Result.GetFile(file);
            var content = original ?? GetPage(watcher.Result, file);

            if (content is null)
            {
                // 404
                return Results.NotFound();
            }

            var contentType = original is not null ? GetMimeType(file) : "text/html";
            return Results.Bytes(content, contentType);
        });

        watcher.Install(async () =>
        {
            if (ClearScreen)
            {
                Console.Clear();
            }

            await hooks.Invalidate();
            var result = await hooks.Track(() => Compile(hooks));

            if (result.Writer.HasFailed)
            {
                return result.Writer;
            }

            _hmrMessage = ComputeMessage(result.Factories, result.Scripts, watcher.Result, result.Writer);
            return result.Writer;
        });

        // Print the real, clickable URL once the server is actually listening —
        // app.Urls is only populated after the host has bound its addresses.
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            Console.WriteLine();
            Console.WriteLine("[netpack] Dev server running:");
            ServerAddress.Print(app);
            Console.WriteLine();
            Console.WriteLine("[netpack] Watching for changes — press Ctrl+C to stop.");
        });

        await app.StartAsync();
        await interruption.Requested;
    }

    /// <summary>The page to show if there has not been a build without errors yet. It is
    /// replaced by the real one as soon as there is one.</summary>
    private IResult ShowErrors()
    {
        var errors = string.Join("\n", _errors.Where(m => m.Severity == NetPack.Syntax.DiagnosticSeverity.Error).Select(m => WebUtility.HtmlEncode(m.ToString())));
        var page = $"<!doctype html><title>Build failed</title><h1>Build failed</h1><pre>{errors}</pre><script>new EventSource('/netpack').addEventListener('reload', () => location.reload())</script>";
        return Results.Content(page, "text/html", Encoding.UTF8, StatusCodes.Status500InternalServerError);
    }

    /// <summary>
    /// The page to show if there is no such file. Usually this is the entry point, whose
    /// router takes care of the rest. If there are several pages, each of them is also
    /// available without the extension.
    /// </summary>
    private byte[]? GetPage(MemoryResultWriter result, string path)
    {
        var name = _pages.Count > 1 ? _pages.FirstOrDefault(m => m == $"{path.TrimEnd('/')}.html") : null;
        return result.GetFile(name ?? _pages.FirstOrDefault() ?? $"{Path.GetFileNameWithoutExtension(FilePaths.First())}.html") ?? result.GetFile("index.html");
    }

    /// <summary>
    /// The response of a site with several pages. In contrast to an application there is no
    /// router that could take care of an unknown path, i.e. it really does not exist.
    /// </summary>
    private IResult ShowSite(MemoryResultWriter result, string path, string siteBase)
    {
        if (path == "/" && siteBase.Trim('/').Length > 0)
        {
            return Results.Redirect(siteBase);
        }

        var file = SitePages.RemoveBase(path, siteBase) is { } local ? SitePages.Find(m => result.GetFile(m) is not null, local) : null;

        if (file is not null)
        {
            return Results.Bytes(result.GetFile(file)!, GetMimeType(file));
        }

        return result.GetFile(SitePages.NotFound) is { } page
            ? Results.Content(Encoding.UTF8.GetString(page), "text/html", Encoding.UTF8, StatusCodes.Status404NotFound)
            : Results.NotFound();
    }

    private string GetMimeType(string name)
    {
        if (name.EndsWith(".map", StringComparison.OrdinalIgnoreCase))
        {
            return "application/json";
        }

        if (provider.TryGetContentType(name, out var contentType))
        {
            return contentType;
        }

        return "application/octet-stream";
    }
}
