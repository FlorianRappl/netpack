namespace NetPack.Graph.Astro;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using NetPack.Assets;
using NetPack.Json;
using NetPack.Syntax;

/// <summary>The builds that make up a site.</summary>
internal enum AstroPassKind
{
    /// <summary>The configuration, which may be written in TypeScript.</summary>
    Config,

    /// <summary>The pages as code that runs in Node to render them.</summary>
    Server,

    /// <summary>The rendered pages along with everything that the browser needs.</summary>
    Client,
}

internal sealed record AstroPass(AstroSite Site, AstroPassKind Kind);

/// <summary>
/// What the builds of a site have in common, see <see cref="Traverse"/>. The first one creates
/// a script with all pages. That one provides the HTML, which together with the scripts of the
/// components is what the second one starts with.
/// </summary>
internal sealed partial class AstroSite : IDisposable
{
    /// <summary>Where the script with the pages is, relative to <see cref="WorkDirectory"/>.</summary>
    public const string SiteDirectory = "site";

    private static readonly string[] ScriptExtensions = [".js", ".ts", ".mjs", ".mts", ".cjs", ".cts"];

    [GeneratedRegex(@"[^\w.-]")]
    private static partial Regex SpecialCharacters();

    private readonly ConcurrentDictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Island> _islands = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<BuildMessage> _messages = [];
    private readonly ConcurrentDictionary<string, bool> _watchedFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _watchedDirectories = new(StringComparer.Ordinal);
    private readonly HashSet<string> _styles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pageStyles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _routes = new(StringComparer.Ordinal);
    private readonly string _host;
    private readonly bool _isQuiet;
    private readonly NodeJs _node;
    private string _actualRoot;
    private string _actualWorkDirectory;

    /// <summary>A component that also runs in the browser.</summary>
    private sealed record Island(string Key, string Path, AstroIsland Component)
    {
        /// <summary>Whether it is rendered at build time, i.e. the pages have its styles.</summary>
        public bool HasMarkup { get; set; }
    }

    public AstroSite(string pages, string root, bool isQuiet)
    {
        PagesDirectory = pages;
        SourceDirectory = Path.GetDirectoryName(pages)!;
        Root = root;
        _isQuiet = isQuiet;
        _node = new NodeJs(root);
        WorkDirectory = CreateWorkDirectory(root);
        _host = Path.Combine(WorkDirectory, "host.mjs");
        File.WriteAllText(_host, AstroResources.Read("host.mjs"));
        File.WriteAllText(Path.Combine(WorkDirectory, "package.json"), """{"type":"module"}""");
        PublicDirectory = Path.Combine(root, "public");
        _actualRoot = Root;
        _actualWorkDirectory = WorkDirectory;
    }

    public string Root { get; }

    public string PagesDirectory { get; }

    public string SourceDirectory { get; }

    /// <summary>
    /// Has the code to run. It has to be within <c>node_modules</c>, as the packages are not
    /// bundled and Node looks for them from there.
    /// </summary>
    public string WorkDirectory { get; }

    public string PublicDirectory { get; private set; }

    public string? SiteUrl { get; private set; }

    public string Base { get; private set; } = "/";

    public bool IsCompressing { get; private set; } = true;

    public IReadOnlyList<AstroOutputFile> Output { get; private set; } = [];

    public IEnumerable<BuildMessage> Messages => _messages;

    public bool HasErrors => _messages.Any(m => m.Severity == DiagnosticSeverity.Error);

    // -- detection -----------------------------------------------------------------

    /// <summary>
    /// Finds the directory with the pages among the entry points. As a convention, this is a
    /// directory with an <c>index.astro</c>, or one called <c>pages</c> with any other
    /// component. A component as the entry point is just that.
    /// </summary>
    public static string? FindPages(IReadOnlyList<string> entries)
    {
        var directories = entries.Where(IsSite).Select(Normalize).Distinct(StringComparer.Ordinal).ToList();
        return directories.Count > 1
            ? throw new InvalidOperationException($"There can only be one directory with the pages of an Astro site, but got '{string.Join("' and '", directories)}'.")
            : directories.FirstOrDefault();
    }

    private static bool IsSite(string path)
    {
        if (!Directory.Exists(path))
        {
            return false;
        }

        if (File.Exists(Path.Combine(path, "index.astro")))
        {
            return true;
        }

        return Path.GetFileName(Normalize(path)) == "pages"
            && !Directory.EnumerateFiles(path, "index.*").Any(m => Helpers.GetType(Path.GetExtension(m)) is ".html" or ".js")
            && Directory.EnumerateFiles(path, "*.astro", SearchOption.AllDirectories).Any();
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public bool IsPages(string entry) => Normalize(entry) == PagesDirectory;

    /// <summary>Lists the files that are a page or an endpoint, relative to the directory.</summary>
    public IReadOnlyList<string> FindRoutes()
    {
        var routes = new List<string>();

        if (FindSource("middleware", "middleware/index") is { } middleware)
        {
            Report(DiagnosticSeverity.Warning, "The middleware is ignored, as there is no server that could run it.", middleware);
        }

        foreach (var file in Directory.EnumerateFiles(PagesDirectory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var name = Path.GetRelativePath(PagesDirectory, file).Replace('\\', '/');
            var extension = Path.GetExtension(file).ToLowerInvariant();
            WatchDirectory(Path.GetDirectoryName(file)!);

            if (name.Split('/').Any(m => m.StartsWith('_') || m.StartsWith('.')) || name.EndsWith(".d.ts", StringComparison.Ordinal))
            {
                continue;
            }

            if (extension is ".astro" or ".md" or ".markdown" or ".html" || ScriptExtensions.Contains(extension))
            {
                routes.Add(name);
                _routes.Add(Path.GetFullPath(file));
            }
            else if (extension == ".mdx")
            {
                Report(DiagnosticSeverity.Error, "MDX is not supported. Use Markdown or an Astro component instead.", file);
            }
            else
            {
                Report(DiagnosticSeverity.Warning, "The file is not a page and therefore ignored. Start its name with an underscore if that is on purpose.", file);
            }
        }

        return routes;
    }

    /// <summary>Tells whether the file is a part of the pages, i.e. may have styles.</summary>
    public bool IsPage(string file) => _routes.Contains(file);

    public static string? FindConfig(string root)
        => ScriptExtensions.Select(m => Path.Combine(root, $"astro.config{m}")).FirstOrDefault(File.Exists);

    /// <summary>Finds the file that defines the collections.</summary>
    public string? FindContentConfig()
        => FindSource("content.config", "content/config");

    private string? FindSource(params string[] names)
        => names
            .SelectMany(name => ScriptExtensions.Select(m => Path.GetFullPath(Path.Combine(SourceDirectory, $"{name}{m}"))))
            .FirstOrDefault(File.Exists);

    private static string CreateWorkDirectory(string root)
    {
        for (var current = root; current is not null; current = Path.GetDirectoryName(current))
        {
            var modules = Path.Combine(current, "node_modules");

            if (Directory.Exists(modules))
            {
                try
                {
                    return Directory.CreateDirectory(Path.Combine(modules, ".netpack", Path.GetRandomFileName())).FullName;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    break; // read-only
                }
            }
        }

        return Directory.CreateTempSubdirectory("netpack-").FullName;
    }

    // -- files that only exist in memory -------------------------------------------

    public bool IsVirtual(string path) => _files.ContainsKey(path);

    public string? GetFile(string path) => _files.GetValueOrDefault(path);

    public void AddFile(string path, string content) => _files[path] = content;

    /// <summary>Chooses a name next to <paramref name="source"/>. It also is the one of the
    /// output, i.e. a part of a URL.</summary>
    private string AddFileFor(string source, string suffix, string content)
    {
        var directory = Path.GetDirectoryName(source)!;
        var original = Path.GetFileName(source);
        var name = SpecialCharacters().Replace(Path.GetFileNameWithoutExtension(source), "_");
        var path = Path.Combine(directory, name + suffix);

        if (File.Exists(path) || !_files.TryAdd(path, content))
        {
            path = Path.Combine(directory, $"{name}-{Hash.Short(original)}{suffix}");
            _files[path] = content;
        }

        return path;
    }

    /// <summary>Provides the callbacks for a component. Its scripts become files next to it,
    /// so that their imports are relative to it.</summary>
    public AstroHost CreateHost(string file)
    {
        var scripts = 0;
        return new AstroHost(AddScript, island => AddIsland(file, island)) { IsCompressing = IsCompressing };

        string AddScript(string code)
        {
            var number = ++scripts;
            return new AstroToken(AddFileFor(file, number == 1 ? ".script.ts" : $".script-{number}.ts", code)).ToString();
        }
    }

    private (string Url, string Key) AddIsland(string importer, AstroIsland component)
    {
        var directory = Path.GetDirectoryName(importer)!;
        var target = Path.GetFullPath(Path.Combine(directory, component.Specifier));

        if (component.Specifier.StartsWith('.'))
        {
            // The same one for all that import it.
            component = component with { Specifier = $"./{Path.GetFileName(target)}" };
        }
        else
        {
            // May depend on where it is imported.
            target = Path.Combine(directory, component.Specifier.Split('/', '\\')[^1]);
        }

        var name = component.ExportName == "default" ? "" : $"#{component.ExportName}";
        var key = $"{Path.GetRelativePath(Root, target).Replace('\\', '/')}{name}";
        var identity = $"{key}\n{component.Specifier}";

        lock (_islands)
        {
            if (!_islands.TryGetValue(identity, out var island))
            {
                var suffix = component.ExportName == "default" ? "" : $".{SpecialCharacters().Replace(component.ExportName, "_")}";
                island = new Island(key, AddFileFor(target, $"{suffix}.island.js", ""), component);
                _islands[identity] = island;
            }

            island.HasMarkup |= !component.IsClientOnly;
            return (new AstroToken(island.Path).ToString(), island.Key);
        }
    }

    // -- styles --------------------------------------------------------------------

    /// <summary>Takes note of the styles of a page along with the files they come from.</summary>
    public void AddStyles(string route, IEnumerable<string> files, string content)
    {
        _styles.UnionWith(files);

        if (!string.IsNullOrWhiteSpace(content))
        {
            _pageStyles[route] = content;
        }
    }

    /// <summary>Creates the stylesheets. Pages with the same styles share one.</summary>
    public void CreateStyleSheets()
    {
        foreach (var group in _pageStyles.GroupBy(m => m.Value, m => m.Key).ToList())
        {
            var routes = group.ToList();
            var source = Path.Combine(PagesDirectory, routes.Count == 1 ? routes[0] : "styles.css");
            var file = AddFileFor(source, ".css", group.Key);

            foreach (var route in routes)
            {
                _pageStyles[route] = file;
            }
        }
    }

    public string? GetStyles(string route) => _pageStyles.GetValueOrDefault(route);

    /// <summary>Tells whether the pages contain what a script would add otherwise.</summary>
    public bool HasStyles(string file) => _styles.Contains(file);

    /// <summary>Lists the scripts whose modules are not known to the pages.</summary>
    public IEnumerable<string> GetIndependentScripts()
    {
        var known = _islands.Values.Where(m => m.HasMarkup).Select(m => m.Path).ToHashSet();
        return _files.Keys.Where(m => !known.Contains(m) && Helpers.GetType(Path.GetExtension(m)) == ".js");
    }

    // -- messages ------------------------------------------------------------------

    /// <summary>Tells whether an earlier build has found the same already. The modules of an
    /// island are a part of both.</summary>
    public bool IsReported(BuildMessage message) => _messages.Contains(message);

    public void Report(DiagnosticSeverity severity, string text, string? file = null)
    {
        var message = new BuildMessage(severity, text, file);
        _messages.Enqueue(message);

        if (!_isQuiet)
        {
            Console.Error.WriteLine($"[netpack] {(severity == DiagnosticSeverity.Error ? "error" : "warning")}: {message}");
        }
    }

    /// <summary>Takes over what is known about an earlier build. Its files are not a part of
    /// the result, but nevertheless have an influence on it.</summary>
    public void Include(BundlerContext context)
    {
        foreach (var message in context.Messages)
        {
            _messages.Enqueue(message);
        }

        foreach (var file in context.Modules.Values.Select(m => m.FileName).Concat(context.WatchedFiles.Keys).Where(m => !IsVirtual(m)))
        {
            WatchFile(file);
        }

        foreach (var directory in context.WatchedDirectories.Keys)
        {
            WatchDirectory(directory);
        }
    }

    public void WatchFile(string file) => _watchedFiles.TryAdd(file, true);

    public void WatchDirectory(string directory) => _watchedDirectories.TryAdd(directory, true);

    /// <summary>The counterpart of <see cref="Include"/> for the last build.</summary>
    public void CopyTo(BundlerContext context)
    {
        foreach (var message in _messages)
        {
            context.AddMessage(message);
        }

        foreach (var file in _watchedFiles.Keys)
        {
            context.WatchedFiles.TryAdd(file, true);
        }

        foreach (var directory in _watchedDirectories.Keys)
        {
            context.WatchedDirectories.TryAdd(directory, true);
        }
    }

    // -- Node ----------------------------------------------------------------------

    private async Task<T> Call<T>(JsonTypeInfo<T> type, string function, params string[] args)
        where T : AstroResult, new()
    {
        var response = await _node.RunCommand("module", [_host, function, .. args]);
        return response.Deserialize(type) ?? new T { Error = $"The command '{function}' failed." };
    }

    public async Task Configure(string? config, string? source, string mode, bool isDevelopment)
    {
        var settings = new AstroSettings
        {
            Root = Root,
            Source = SourceDirectory,
            Config = config,
            Mode = mode,
            IsDevelopment = isDevelopment,
            ImageTypes = [.. AssetProcessorFactory.Extensions.Select(m => m.ToLowerInvariant())],
        };
        var result = await Call(SourceGenerationContext.Default.AstroConfigResult, "configure", JsonSerializer.Serialize(settings, SourceGenerationContext.Default.AstroSettings));

        if (result.Error is not null)
        {
            Report(DiagnosticSeverity.Error, $"The configuration cannot be used. {result.Error}", source);
            return;
        }

        SiteUrl = string.IsNullOrEmpty(result.Site) ? null : result.Site;
        Base = result.Base ?? "/";
        IsCompressing = result.IsCompressing;
        PublicDirectory = result.PublicDirectory ?? PublicDirectory;
        _actualRoot = result.ActualRoot ?? Root;
        _actualWorkDirectory = result.ActualWorkDirectory ?? WorkDirectory;

        foreach (var ignored in result.Ignored ?? [])
        {
            Report(DiagnosticSeverity.Warning, $"Not supported and therefore ignored: {ignored}.", source);
        }
    }

    public async Task<string> CompileMarkdown(string file)
    {
        var name = Path.GetRelativePath(PagesDirectory, file).Replace('\\', '/');
        var url = "";

        if (!name.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(name))
        {
            var path = name[..^Path.GetExtension(name).Length];
            path = path == "index" ? "" : path.EndsWith("/index", StringComparison.Ordinal) ? path[..^"/index".Length] : path;
            url = $"{Base.TrimEnd('/')}/{path}";
        }

        var result = await Call(SourceGenerationContext.Default.AstroMarkdownResult, "compileMarkdown", file, url);

        foreach (var image in result.Files ?? [])
        {
            WatchFile(image);
        }

        return result.Js ?? throw new InvalidOperationException(result.Error);
    }

    public async Task<AstroImageResult> MeasureImage(string file)
    {
        var result = await Call(SourceGenerationContext.Default.AstroImageResult, "image", file);
        return result.Error is null ? result : throw new InvalidOperationException(result.Error);
    }

    /// <summary>Runs the script with the pages and keeps what it provides.</summary>
    public async Task Render(string script)
    {
        var result = await Call(SourceGenerationContext.Default.AstroRenderResult, "render", script);

        if (result.Error is not null)
        {
            Report(DiagnosticSeverity.Error, $"The pages could not be rendered. {Describe(result.Error, result.Stack, null)}", PagesDirectory);
            return;
        }

        foreach (var error in result.Errors)
        {
            var page = string.IsNullOrEmpty(error.Route) ? null : Path.GetFullPath(Path.Combine(PagesDirectory, error.Route));
            Report(DiagnosticSeverity.Error, Describe(error.Message ?? "", error.Stack, page), page);
        }

        foreach (var page in result.Skipped)
        {
            Report(DiagnosticSeverity.Warning, "The page is left out, as it can only be rendered on demand ('prerender' is false).", Path.GetFullPath(Path.Combine(PagesDirectory, page)));
        }

        foreach (var warning in result.Warnings)
        {
            Report(DiagnosticSeverity.Warning, warning);
        }

        foreach (var file in result.WatchedFiles)
        {
            WatchFile(file);
        }

        foreach (var directory in result.WatchedDirectories)
        {
            WatchDirectory(directory);
        }

        foreach (var island in _islands.Values)
        {
            if (result.Islands.TryGetValue(new AstroToken(island.Path).ToString(), out var framework))
            {
                _files[island.Path] = CreateIslandScript(island, framework);
            }
        }

        Output = result.Files;
    }

    /// <summary>Adds the file of the project in which the error has occurred, as this is often
    /// not the page but a component of it.</summary>
    private string Describe(string message, string? stack, string? page)
    {
        // The source map has the paths relative to the project, but is written to another place.
        // Node follows links (on macOS already the one of the temporary directory), while the
        // paths of the bundler are those that the user has chosen.
        var output = Path.Combine(_actualWorkDirectory, SiteDirectory) + Path.DirectorySeparatorChar;
        var root = Path.TrimEndingDirectorySeparator(_actualRoot) + Path.DirectorySeparatorChar;

        foreach (var line in stack?.Split('\n') ?? [])
        {
            var match = Location().Match(line);

            if (match.Success)
            {
                var path = match.Groups[1].Value;
                var file = Path.GetFullPath(path.StartsWith("file:", StringComparison.Ordinal) ? new Uri(path).LocalPath : path);

                if (file.StartsWith(output, StringComparison.Ordinal))
                {
                    file = Path.Combine(Root, file[output.Length..]);
                }
                else if (file.StartsWith(root, StringComparison.Ordinal))
                {
                    file = Path.Combine(Root, file[root.Length..]);
                }

                if (file.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !file.Contains("node_modules") && File.Exists(file))
                {
                    return file == page ? message : $"{message} (in {Path.GetRelativePath(Root, file).Replace('\\', '/')})";
                }
            }
        }

        return message;
    }

    [GeneratedRegex(@"((?:file:|/|[A-Za-z]:[\\/])[^()]*?):\d+:\d+\)?\s*$")]
    private static partial Regex Location();

    private string CreateIslandScript(Island island, string framework)
    {
        var adapter = Path.Combine(Root, $"netpack-astro-{framework}-client.js");
        AddFile(adapter, AstroResources.Read($"{framework}-client.js"));
        var component = string.Concat(island.Component.ExportName.Split('.').Select(m => $"[{CssModules.JsString(m)}]"));
        return $$"""
            import { define } from "netpack:astro/client";
            define({{CssModules.JsString(island.Key)}}, () => Promise.all([
              import({{CssModules.JsString(island.Component.Specifier)}}).then((m) => m{{component}}),
              import({{CssModules.JsString(adapter)}}).then((m) => m.default),
            ]));
            """;
    }

    public void Dispose()
    {
        _node.Dispose();

        try
        {
            Directory.Delete(WorkDirectory, true);

            if (Path.GetDirectoryName(WorkDirectory) is { } parent && Path.GetFileName(parent) == ".netpack")
            {
                Directory.Delete(parent); // fails if there is another build
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use, e.g. by a Node process that is about to end.
        }
    }
}
