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

    // The current server-sent-event payload consumed by the browser client.
    private volatile string _hmrMessage = ReloadMessage;

    [Value(0, HelpText = "The entry point file where the bundler should start.")]
    public string FilePath { get; set; } = "";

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
        var file = Path.Combine(Environment.CurrentDirectory, FilePath);
        var defines = BundleCommand.ParseKeyValues(Define, "define");
        var aliases = BundleCommand.ParseKeyValues(Alias, "alias");
        var loaders = BundleCommand.ParseKeyValues(Loader, "loader");
        Console.WriteLine("[netpack] Starting build ...");
        using var graph = await Traverse.From(file, Externals, Shared, _moduleIds, devServer: true, defines: defines, envVars: EnvLoader.LoadExpressions(Environment.CurrentDirectory), aliases: aliases, loaders: loaders, directoryFiles: _resolutionCache, buildCache: _buildCache, codegenCache: _codegenCache, renderCache: _renderCache, passContext: _passContext, splitChunks: BundleCommand.ParseSplitChunks(SplitChunksJson), hookModules: PresetArgs.Hooks, cssMode: BundleCommand.ParseCssMode(Css), target: BundleCommand.ParseTarget(Target), provide: BundleCommand.ParseKeyValues(Provide, "provide"));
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
            WithSourceMaps = true,
            Banner = Banner,
            Licenses = BundleCommand.ParseLicenses(Licenses),
            EnableModulePreload = Preload && !NoPreload,
            InlineLimit = InlineLimit,
        };
        await compilation.WriteOut(options);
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
        if (string.IsNullOrEmpty(FilePath))
        {
            throw new InvalidOperationException("You must specify an entry point.");
        }

        var proxy = new DevProxy(BundleCommand.ParseKeyValues(Proxy, "proxy"));
        await using var hooks = RunHooks.For(Path.Combine(Environment.CurrentDirectory, FilePath), PresetArgs.Hooks, isDevelopment: true, isWatching: true);
        using var interruption = new Interruption();
        var initial = await hooks.Track(() => Compile(hooks));
        _factories = initial.Factories;

        if (initial.Writer.HasFailed)
        {
            Console.Error.WriteLine("[netpack] Build failed: The project has errors.");
        }

        using var watcher = new FileWatcher<MemoryResultWriter>(initial.Writer, WatchDelay, invalidateDirectory: _resolutionCache.Invalidate);

        var address = $"http://localhost:{Port}";
        var app = LiveServer.Create(address, watcher, () => _hmrMessage);
        proxy.Install(app);

        app.MapGet("/", () =>
        {
            if (watcher.Result.HasFailed)
            {
                return ShowErrors();
            }

            var content = GetPage(watcher.Result);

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

            var original = watcher.Result.GetFile(file);
            var content = original ?? GetPage(watcher.Result);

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
            IEnumerable<string> urls = app.Urls.Count > 0 ? app.Urls : new[] { address };

            Console.WriteLine();
            Console.WriteLine("[netpack] Dev server running:");

            foreach (var url in urls)
            {
                // Normalize wildcard binds to a link the user can actually click.
                var shown = url
                    .Replace("http://0.0.0.0", "http://localhost")
                    .Replace("http://[::]", "http://localhost")
                    .Replace("https://0.0.0.0", "https://localhost")
                    .Replace("https://[::]", "https://localhost")
                    .TrimEnd('/');
                Console.WriteLine("            Local:   {0}/", shown);
            }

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

    /// <summary>The page to show if none is asked for, i.e. the entry point.</summary>
    private byte[]? GetPage(MemoryResultWriter result)
        => result.GetFile($"{Path.GetFileNameWithoutExtension(FilePath)}.html") ?? result.GetFile("index.html");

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
