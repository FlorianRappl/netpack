namespace NetPack.Graph;

using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using NetPack.Fragments;
using NetPack.Graph.Astro;
using NetPack.Graph.Bundles;
using NetPack.Graph.Writers;
using NetPack.Syntax;

// Everything about Astro: components on their own as well as complete sites.
public partial class Traverse
{
    private const string AstroImageLoader = "astroimage";

    [GeneratedRegex(@"^export default (?:function\s+)?([\w$]+)", RegexOptions.Multiline)]
    private static partial Regex DefaultExport();

    /// <summary>
    /// Builds a site with a page per file of the given directory. That takes two builds. The
    /// first one bundles the pages for Node, where they provide their HTML. The second one
    /// starts with that HTML instead of the pages, and is what the caller gets.
    /// </summary>
    private static async Task<Traverse> BuildSite(BuildSettings settings, string pages)
    {
        if (settings.Frameworks.GetValueOrDefault("solid")?.Include is not null)
        {
            // Nothing tells the components apart, they are just functions.
            throw new InvalidOperationException("There can only be one meaning of JSX in an Astro site, so the framework 'solid' cannot be limited to some files.");
        }

        var mode = GetMode(settings.DevServer, settings.Mode);
        using var site = new AstroSite(pages, FindRoot(pages) ?? Path.GetDirectoryName(pages)!, settings.IsQuiet);
        var server = new BuildSettings([])
        {
            Externals = settings.Externals,
            Platform = Platform.Node,
            Defines = settings.Defines,
            Aliases = settings.Aliases,
            Loaders = settings.Loaders,
            Conditions = settings.Conditions,
            Mode = mode,
            EnvVars = settings.EnvVars,
            DirectoryFiles = settings.DirectoryFiles,
            IsQuiet = settings.IsQuiet,
            Provide = settings.Provide,
            IsHydratable = true,
            Frameworks = settings.Frameworks,
        };

        await Configure(site, server, IsDevelopment(settings.DevServer, settings.Mode));

        if (!site.HasErrors && site.FindRoutes() is var routes && !site.HasErrors)
        {
            var entry = Path.Combine(site.SourceDirectory, "netpack-astro-site.js");
            using var graph = await Build(server with
            {
                Entries = [entry],
                Defines = GetSiteDefines(site, settings.Defines, isServer: true),
                Pass = new AstroPass(site, AstroPassKind.Server),
            }, traverse => traverse.AddSiteScript(site, entry, routes));
            site.Include(graph.Context);

            if (!site.HasErrors)
            {
                await site.Render(await graph.WriteScript(entry, AstroSite.SiteDirectory));
            }
        }

        var result = await Build(settings with
        {
            Defines = GetSiteDefines(site, settings.Defines, isServer: false),
            IsHydratable = true,
            Pass = new AstroPass(site, AstroPassKind.Client),
        });
        result.Context.DefaultPublicPath = site.Base;
        return result;
    }

    /// <summary>Evaluates the configuration, which decides about the URLs.</summary>
    private static async Task Configure(AstroSite site, BuildSettings server, bool isDevelopment)
    {
        var config = AstroSite.FindConfig(site.Root);
        var script = default(string);
        // Creating one later on makes a difference, too.
        site.WatchDirectory(site.Root);

        if (config is not null)
        {
            using var graph = await Build(server with
            {
                Entries = [config],
                ExternalPackages = true,
                Pass = new AstroPass(site, AstroPassKind.Config),
            });
            site.Include(graph.Context);

            if (site.HasErrors)
            {
                return;
            }

            script = await graph.WriteScript(config, "config");
        }

        await site.Configure(script, config, server.Mode!, isDevelopment);
    }

    private static IReadOnlyDictionary<string, string> GetSiteDefines(AstroSite site, IReadOnlyDictionary<string, string>? defines, bool isServer)
    {
        var result = new Dictionary<string, string>
        {
            ["import.meta.env.SITE"] = site.SiteUrl is null ? "undefined" : JsonString(site.SiteUrl),
            ["import.meta.env.BASE_URL"] = JsonString(site.Base),
            ["import.meta.env.ASSETS_PREFIX"] = "undefined",
            ["import.meta.env.SSR"] = isServer ? "true" : "false",
        };

        foreach (var (name, value) in defines ?? new Dictionary<string, string>())
        {
            result[name] = value;
        }

        return result;
    }

    /// <summary>Writes a build for Node to the disk and provides the path of its script.</summary>
    private async Task<string> WriteScript(string entry, string directory)
    {
        var target = Path.Combine(_pass!.Site.WorkDirectory, directory);
        Directory.CreateDirectory(target);

        // Files like images are part of the next build. The code only has their placeholders.
        foreach (var node in _context.Assets.Keys.Where(m => m.Type != ".wasm"))
        {
            _context.Assets.TryRemove(node, out _);
        }

        await new DiskResultWriter(_context, target).WriteOut(new OutputOptions
        {
            IsOptimizing = false,
            IsReloading = false,
            // To find the component in which an error has occurred.
            SourceMaps = SourceMapMode.Linked,
            SourcesContent = false,
        });
        return Path.Combine(target, _context.Bundles[_context.Modules[entry]].GetFileName());
    }

    // -- the first build -----------------------------------------------------------

    /// <summary>Creates the entry point, which refers to all pages.</summary>
    private async Task AddSiteScript(AstroSite site, string entry, IReadOnlyList<string> routes)
    {
        var sb = new StringBuilder();
        sb.Append("import { createSite } from \"netpack:astro/site\";\n");

        if (site.FindContentConfig() is { } content)
        {
            // Comes first, as an endpoint may already ask for a collection when it is loaded.
            var setup = Path.Combine(site.SourceDirectory, "netpack-astro-content.js");
            site.AddFile(setup, $"import * as config from {JsonString(content)};\nimport {{ register }} from \"astro:content\";\nregister(config.collections);\n");
            sb.Append("import ").Append(JsonString(setup)).Append(";\n");
        }
        else
        {
            site.WatchDirectory(site.SourceDirectory);
        }

        for (var i = 0; i < routes.Count; i++)
        {
            sb.Append("import * as p").Append(i).Append(" from ").Append(JsonString(Path.GetFullPath(Path.Combine(site.PagesDirectory, routes[i])))).Append(";\n");
        }

        sb.Append("const pages = [");
        sb.AppendJoin(", ", routes.Select((m, i) => $"[{JsonString(m)}, p{i}]"));
        sb.Append("];\nconst renderers = {");

        await foreach (var name in FindFrameworks())
        {
            // Files of their own, as they are only loaded if there is such a component.
            var renderer = Path.Combine(_context.Root, $"netpack-astro-{name}-server.js");
            site.AddFile(renderer, AstroResources.Read($"{name}-server.js"));
            sb.Append(name).Append(": () => import(").Append(JsonString(renderer)).Append("), ");
        }

        sb.Append("};\nexport default (config) => createSite({ pages, renderers, config });\n");
        site.AddFile(entry, sb.ToString());
    }

    private async IAsyncEnumerable<string> FindFrameworks()
    {
        foreach (var (name, package) in new[] { ("svelte", "svelte/server"), ("vue", "vue/server-renderer") })
        {
            if (_frameworks.Any(m => m.Name == name) && await ResolveFromNodeModules(_context.Root, package) is not null)
            {
                yield return name;
            }
        }

        // There is only one meaning of JSX in a project.
        var (jsx, renderer) = _context.UseSolid ? ("solid", "solid-js/web")
            : _context.JsxImportSource == "preact" ? ("preact", "preact-render-to-string")
            : ("react", "react-dom/server");

        if (await ResolveFromNodeModules(_context.Root, renderer) is not null)
        {
            yield return jsx;
        }
    }

    /// <summary>
    /// Creates a stylesheet for each page with everything that its components need, in the
    /// order in which they are imported.
    /// </summary>
    private void CollectPageStyles(AstroSite site)
    {
        foreach (var page in _context.Modules.Values.Where(m => site.IsPage(m.FileName)).OrderBy(m => m.FileName, StringComparer.Ordinal).ToList())
        {
            var imports = new List<string>();
            var body = new StringBuilder();
            var nodes = FindCssImports(page).Where(m => m.Loader is null).ToList();

            foreach (var node in nodes)
            {
                var (css, references) = CssWriter.GetText(_context, node);

                if (_context.CssModuleNodes.ContainsKey(node))
                {
                    var relative = Path.GetRelativePath(_context.Root, node.FileName).Replace('\\', '/');
                    (_, css) = CssModules.Rewrite(CssWriter.Parse(css), relative, hashClasses: true);
                }

                for (var i = 0; i < references.Count; i++)
                {
                    css = css.Replace(CssWriter.GetReferenceName(i), GetToken(references[i]), StringComparison.Ordinal);
                }

                // Only valid in front of all rules.
                var (statements, start) = CssReferences.ReadImports(css);
                imports.AddRange(statements.Select(m => m.Text));
                body.Append(css, start, css.Length - start).Append('\n');
            }

            var text = string.Concat(imports.Distinct().Select(m => $"{m}\n")) + body;
            site.AddStyles(Path.GetRelativePath(site.PagesDirectory, page.FileName).Replace('\\', '/'), nodes.Select(m => m.FileName), text);
        }

        site.CreateStyleSheets();
    }

    private static string GetToken(Node node)
        => new AstroToken(node.FileName, node.VariantWidth, node.VariantHeight, node.VariantFormat).ToString();

    /// <summary>
    /// Compiles what only a site knows about: Markdown, and pages that are plain HTML. For
    /// everything that is not code there is only a placeholder.
    /// </summary>
    private async Task<bool> ProcessAstroContent(Node node, byte[] bytes, Bundle bundle)
    {
        var site = _pass!.Site;
        string code;

        switch (node.Extension.ToLowerInvariant())
        {
            case ".md" or ".markdown" when ResolveLoader(node) is null:
                code = await site.CompileMarkdown(node.FileName);
                break;
            case ".mdx":
                throw new InvalidOperationException($"'{node.FileName}' cannot be used, as MDX is not supported.");
            case ".html" when site.IsPage(node.FileName):
                code = $"import {{ $$component, $$raw }} from \"{AstroSfc.Runtime}\";\nexport default $$component(async () => $$raw({JsonString(DecodeText(bytes))}), {JsonString(Path.GetFileName(node.FileName))});";
                break;
            default:
                if (node.Type is ".js" or ".css" or ".html" or ".json" or ".codegen" or ".wasm" || ResolveLoader(node) is not null)
                {
                    return false;
                }

                await ProcessInlineModule(node, bytes, JsonString(GetToken(node)), bundle);
                return true;
        }

        _context.JsFragments.TryAdd(node, await ParseJsModule(bundle, node, code));
        return true;
    }

    // Allows to tell a component from those of other frameworks, which are functions, too.
    private static string MarkSvelteComponent(string source)
        => DefaultExport().Match(source) is { Success: true } match
            ? $"{source}\n{match.Groups[1].Value}[Symbol.for(\"netpack:svelte\")] = true;\n"
            : source;

    /// <summary>The code of a page is written to another place, but still refers to files
    /// relative to its original one.</summary>
    private void ReplaceModuleUrl(Node current, Syntax.Ast.SourceFile ast, string content)
    {
        if (_pass is { Kind: AstroPassKind.Server or AstroPassKind.Config } && content.Contains("import.meta.url", StringComparison.Ordinal))
        {
            new Constants([KeyValuePair.Create("import.meta.url", JsonString(new Uri(current.FileName).AbsoluteUri))]).Replace(ast, content);
        }
    }

    // -- the second build ----------------------------------------------------------

    /// <summary>Adds the rendered pages along with the files next to them.</summary>
    private async Task<IReadOnlyList<Node>> AddPages(AstroSite site)
    {
        site.CopyTo(_context);
        var pages = new List<Node>();

        foreach (var file in site.Output)
        {
            var isPage = file.Html is not null;
            var bytes = isPage ? [] : Convert.FromBase64String(file.Body ?? "");
            var text = file.Html ?? Encoding.UTF8.GetString(bytes);
            var node = new Node(Path.GetFullPath(Path.Combine(site.PagesDirectory, file.Name)), isPage ? Encoding.UTF8.GetByteCount(text) : bytes.Length);
            _context.Modules.TryAdd($"{node.FileName}?page", node);
            pages.Add(node);

            if (!isPage && !AstroToken.Find(text).Any())
            {
                _context.Assets.TryAdd(node, new Asset(node, node.Type, bytes, staticPath: file.Name));
                continue;
            }

            var bundle = new PageBundle(_context, node, BundleFlags.Primary) { FixedName = file.Name };
            _context.Bundles.TryAdd(node, bundle);
            var tokens = AstroToken.Find(text).ToList();
            var targets = await Task.WhenAll(tokens.Select(m => AddToken(bundle, node, m)));
            var styles = !isPage || file.IsPartial ? null : site.GetStyles(file.Route);
            _context.PageFragments[node] = new PageFragment(
                text,
                tokens.Zip(targets).Where(m => m.Second is not null).ToDictionary(m => m.First, m => m.Second!),
                styles is null ? null : await AddToken(bundle, node, new AstroToken(styles)));
        }

        if (pages.Count > 0)
        {
            await AddStaticAssets(pages[0], site.PublicDirectory);
        }
        else if (!_context.HasErrors)
        {
            var text = "There is no page.";
            Report(new BuildMessage(DiagnosticSeverity.Error, text, site.PagesDirectory), text);
        }

        return pages;
    }

    /// <summary>Adds the file behind a placeholder. Scripts and stylesheets are only loaded by
    /// the page, i.e. start a bundle of their own.</summary>
    private async Task<Node?> AddToken(Bundle? bundle, Node parent, AstroToken token)
    {
        var extension = Path.GetExtension(token.Path);

        if (IsVirtual(token.Path))
        {
            var module = await AddToBundle(null, token.Path);
            parent.References.Add(module);
            return module;
        }

        var isPlain = Helpers.GetType(extension) is not (".js" or ".css" or ".html" or ".json" or ".codegen") && !_context.Loaders.ContainsKey(extension.ToLowerInvariant());
        var asset = await AddToBundle(bundle ?? parent.Host, token.Path, new FileUsage(token.Width, token.Height, token.Format) { Loader = isPlain ? null : "file" });
        parent.Children.Add(asset);
        return asset;
    }

    private HashSet<Node>? _independentStyles;

    /// <summary>
    /// Tells whether a stylesheet is a part of the pages, i.e. must not be added by a script. If
    /// it belongs to something that only exists in the browser, there may be a page without.
    /// </summary>
    private bool IsStyledByPages(Node css)
    {
        if (_pass is not { Kind: AstroPassKind.Client, Site: var site })
        {
            return _pass is { Kind: AstroPassKind.Server };
        }

        if (!site.HasStyles(css.FileName))
        {
            return false;
        }

        _independentStyles ??= site.GetIndependentScripts()
            .Select(m => _context.Modules.GetValueOrDefault(m))
            .OfType<Node>()
            .SelectMany(m => _context.GetPageModules(m))
            .ToHashSet();
        return !_independentStyles.Contains(css);
    }

    // -- both ----------------------------------------------------------------------

    private bool IsVirtual(string path) => _pass?.Site.IsVirtual(path) == true;

    private byte[]? ReadVirtual(string path) => _pass?.Site.GetFile(path) is { } content ? Encoding.UTF8.GetBytes(content) : null;

    /// <summary>
    /// Handles the import of a package, which is different from other builds. Astro itself is
    /// not involved, so its modules either come from netpack or do not exist. All others are
    /// loaded by Node when the pages are rendered, unless they need to be compiled.
    /// </summary>
    private async Task<(bool IsHandled, Node? Module)> ProcessAstroPackage(Bundle? bundle, Node parent, string name, ReferenceOptions variant)
    {
        if (name is "astro/zod" or "astro:schema")
        {
            return (true, await AddHelpers(bundle ?? parent.Host!, parent, "astro/zod", "netpack-astro-zod.js", await GetZodCode()));
        }

        if (name == "astro" || name.StartsWith("astro:", StringComparison.Ordinal) || name.StartsWith("astro/", StringComparison.Ordinal))
        {
            var text = $"'{name}' is not supported.";
            Report(new BuildMessage(DiagnosticSeverity.Error, text, parent.FileName), $"{parent.FileName}: {text}");
            return (true, null);
        }

        if (_pass is { Kind: AstroPassKind.Server } && await FindInstalledModule(parent, name) is { } external)
        {
            return (true, AddExternalReference(parent, external, variant.Attributes, isLazy: bundle is null));
        }

        return (false, null);
    }

    /// <summary>Provides the name of a module that Node can load on its own.</summary>
    private async Task<string?> FindInstalledModule(Node parent, string name)
    {
        // It is the project that has to know it, as this is where the code is run.
        if (name.Contains('?')
            || await ResolveFromNodeModules(parent.ParentDir, name) is not { } file
            || Path.GetExtension(file) is not (".js" or ".mjs" or ".cjs")
            || await ResolveFromNodeModules(_context.Root, name) != file)
        {
            return null;
        }

        var (package, subpath) = SplitPackageSpecifier(name);
        var path = file.Replace('\\', '/');

        // Without `exports` Node wants the complete name of a file.
        if (subpath != "." && Path.GetExtension(name) != Path.GetExtension(file)
            && path.LastIndexOf($"/{name}", StringComparison.Ordinal) is var index and >= 0
            && path[(index + 1)..] is var full
            && full[name.Length..] is ".js" or ".cjs" or ".mjs" or "/index.js" or "/index.cjs" or "/index.mjs"
            && FindNodeModulesOwner(_context.Root) is { } owner
            && !(await LoadDependency(Path.Combine(FindPackageLocation(owner, package), "package.json"))).HasExports)
        {
            return full;
        }

        return name;
    }

    /// <summary>The package for the schemas is one that Astro brings along.</summary>
    private async Task<string> GetZodCode()
    {
        var file = await ResolveFromNodeModules(_context.Root, "zod");

        if (file is null && FindNodeModulesOwner(_context.Root) is { } owner && FindPackageLocation(owner, "astro") is var astro && Directory.Exists(astro))
        {
            file = await ResolveFromNodeModules(astro, "zod");
        }

        return file is null
            ? "export const z = new Proxy({}, { get() { throw new Error(\"The schemas of collections require the package 'zod'. Install it with: npm install zod\"); } });\nexport default z;"
            : $"import {{ z }} from {JsonString(file)};\nexport {{ z, z as default }};";
    }

    /// <summary>An imported image is an object with its location and size.</summary>
    private string? GetAstroLoader(Node parent, string name, string path)
        => _pass is { Kind: AstroPassKind.Server or AstroPassKind.Client }
            && name == path
            && parent.Type is not (".css" or ".html")
            && !parent.IsInPackage
            && Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".svg" or ".avif" or ".tiff"
            && !_context.Loaders.ContainsKey(Path.GetExtension(path).ToLowerInvariant())
                ? AstroImageLoader
                : null;

    private async Task ProcessAstroImage(Node current, Bundle bundle)
    {
        string code;

        if (_pass!.Kind == AstroPassKind.Server)
        {
            code = $"import {{ createImage }} from \"astro:assets\";\nexport default createImage({JsonString(current.FileName)});";
        }
        else
        {
            var image = await _pass.Site.MeasureImage(current.FileName);
            code = $"import src from {JsonString($"{current.FileName}?url")};\nexport default {{ src, width: {image.Width}, height: {image.Height}, format: {JsonString(image.Format ?? "")} }};";
        }

        _context.JsFragments.TryAdd(current, await ParseJsModule(bundle, current, code));
    }

    // -- components ----------------------------------------------------------------

    private sealed class AstroFramework(Traverse graph) : Framework
    {
        public override string Name => "astro";

        public override string Extension => ".astro";

        /// <summary>
        /// Compiles a component to a JavaScript module, see <see cref="AstroSfc"/>. As part of a
        /// site its styles and scripts end up in files. Otherwise the component writes the
        /// styles by itself, and there is nobody to take care of the scripts.
        /// </summary>
        public override async Task<string> CompileComponent(Node current, string text)
        {
            var relative = Path.GetRelativePath(graph._context.Root, current.FileName).Replace('\\', '/');
            var isSite = graph._pass is { Kind: AstroPassKind.Server };
            var source = "export default () => \"\";";

            try
            {
                var module = AstroSfc.Compile(text, current.FileName, relative, isSite ? graph._pass!.Site.CreateHost(current.FileName) : null);
                source = module.Code;

                foreach (var warning in module.Warnings)
                {
                    ReportSfc(current, text, DiagnosticSeverity.Warning, warning.Message, warning.Offset);
                }

                if (module.Styles.Count > 0)
                {
                    graph._componentStyles[current] = await CreateStyles(current, module.Styles, AstroSfc.GetScope(relative));
                    // Those of the imported components come first.
                    source += isSite ? $"import \"{ComponentStyles}\";\n" : $"import {{ styles as {AstroSfc.InlineStyles} }} from \"{ComponentStyles}\";\n";
                }
            }
            catch (AstroException ex)
            {
                ReportSfc(current, text, DiagnosticSeverity.Error, ex.Message, ex.Offset);
            }

            return source;
        }

        private async Task<string> CreateStyles(Node current, IReadOnlyList<AstroStyle> styles, string scope)
        {
            var sb = new StringBuilder();

            foreach (var style in styles)
            {
                var isKnown = style.Language switch
                {
                    "scss" or "sass" => graph._context.Features.HasFlag(FeatureFlags.Sass),
                    "less" => graph._context.Features.HasFlag(FeatureFlags.Less),
                    null or "" or "css" or "postcss" or "pcss" => true,
                    _ => false,
                };

                if (!isKnown)
                {
                    var text = $"The language '{style.Language}' of a <style> is not supported, or its package is not installed.";
                    graph.Report(new BuildMessage(DiagnosticSeverity.Error, text, current.FileName), $"{current.FileName}: {text}");
                    continue;
                }

                var css = await graph.PreprocessComponentStyle(style.Content, current.FileName, style.Language);
                sb.Append(style.IsGlobal ? css : AstroStyles.Scope(css, scope)).Append('\n');
            }

            return sb.ToString();
        }

        private void ReportSfc(Node current, string text, DiagnosticSeverity severity, string message, int offset)
        {
            var before = text.AsSpan(0, Math.Clamp(offset, 0, text.Length));
            var entry = new BuildMessage(severity, message, current.FileName, before.Count('\n') + 1, before.Length - before.LastIndexOf('\n'));
            graph.Report(entry, entry.ToString());
        }
    }
}
