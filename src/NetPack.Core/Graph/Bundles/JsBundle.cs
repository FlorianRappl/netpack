namespace NetPack.Graph.Bundles;

using System.Text;
using NetPack.Fragments;
using NetPack.Syntax;
using NetPack.Syntax.Minifier;
using NetPack.Syntax.Printer;
using Ast = NetPack.Syntax.Ast;
using GraphNode = NetPack.Graph.Node;

/// <summary>
/// Bundles a JavaScript module graph into a single module. The linkage at the
/// module boundary — how the bundle imports its shared siblings and externals,
/// exports the entry/registry, resolves dynamic imports and asset URLs, and is
/// wrapped — is delegated to a <see cref="JsModuleFormat"/> chosen from
/// <see cref="OutputOptions.Format"/> (ESM by default).
///
/// Every module is lowered into a factory <c>(module, exports, require) =&gt; { … }</c>
/// stored in a registry keyed by a compact integer id. A tiny <c>require</c>
/// runtime instantiates modules lazily and — crucially — registers a module's
/// <c>exports</c> object in the cache <i>before</i> running its factory, so
/// circular dependencies observe the in-progress exports (matching CommonJS /
/// webpack semantics) instead of <c>undefined</c>.
///
/// When <see cref="OutputOptions.IsReloading"/> is set (dev server) the runtime
/// additionally exposes a <c>module.hot</c> API and a <c>globalThis.__netpack</c>
/// entry point so individual module factories can be swapped without a full
/// reload. In optimizing builds the whole thing is run through the
/// <see cref="Mangler"/> and printed compactly.
/// </summary>
public sealed partial class JsBundle(BundlerContext context, GraphNode root, BundleFlags flags) : Bundle(context, root, flags)
{
    // Runtime symbols. These live at module scope and are intentionally short;
    // the mangler leaves module-scope names alone, so we keep them tiny here.
    private const string Registry = JsRuntime.Registry;
    private const string Require = JsRuntime.Require;

    public override Task<Stream> CreateStream(OutputOptions options)
    {
        return Task.FromResult<Stream>(Encode(Render(options)));
    }

    public string Stringify(OutputOptions options) => Render(options).ToString();

    /// <summary>Encodes the text piece by piece, as it is too large to be copied without
    /// need.</summary>
    private static MemoryStream Encode(StringBuilder text)
    {
        var encoder = Encoding.UTF8.GetEncoder();
        var content = new MemoryStream(text.Length + 16);
        var buffer = Array.Empty<byte>();

        foreach (var chunk in text.GetChunks())
        {
            // The encoder keeps the first half of a pair of surrogates for the next piece.
            var size = Encoding.UTF8.GetMaxByteCount(chunk.Length + 1);

            if (buffer.Length < size)
            {
                buffer = new byte[size];
            }

            content.Write(buffer, 0, encoder.GetBytes(chunk.Span, buffer, flush: false));
        }

        content.Write(buffer, 0, encoder.GetBytes([], buffer, flush: true));
        content.Position = 0;
        return content;
    }

    private StringBuilder Render(OutputOptions options)
    {
        SourceMap = null;

        if (IsStandalone)
        {
            // There is no page that could update its modules.
            options = options with { IsReloading = false };
        }

        var format = IsStandalone ? GetStandaloneFormat(options) : JsModuleFormats.For(options);
        format.Bundle = this;
        var transpiler = new JsxToJavaScriptTranspiler(this, format, options);

        // Render cache: skip transpile + print for unchanged chunks.
        var signature = _context.RenderCache is not null ? transpiler.GetRenderSignature() : null;

        if (signature is not null && _context.RenderCache?.Get(Root.Key, signature) is { } cached)
        {
            // The length of the source map (0 for none), the map and finally the code.
            var length = BitConverter.ToInt32(cached, 0);
            SourceMap = length > 0 ? cached[4..(4 + length)] : null;
            return new StringBuilder(Encoding.UTF8.GetString(cached.AsSpan(4 + length)));
        }

        var ast = transpiler.Transpile();

        if (options.IsOptimizing)
        {
            new Mangler().Process(ast);
        }

        var printerOptions = (options.IsOptimizing ? PrinterOptions.Compact : PrinterOptions.Pretty) with { EscapeSeparators = EscapesSeparators };

        StringBuilder code;

        if (options.SourceMaps == SourceMapMode.None)
        {
            code = ApplyPreamble(JsPrinter.PrintText(ast, printerOptions), options);
        }
        else
        {
            var isInline = options.SourceMaps == SourceMapMode.Inline;
            // Within the bundle there is no need to say which one it belongs to. As the name
            // may still change (see HashedNames) this would not even be possible.
            var builder = new SourceMapBuilder(isInline ? null : GetFileName(), _context.Root, options.SourcesContent);
            code = ApplyPreamble(JsPrinter.PrintText(ast, printerOptions, builder), options, builder);
            var map = Encoding.UTF8.GetBytes(builder.ToJson());

            if (isInline)
            {
                code.Append("\n//# sourceMappingURL=").Append(Helpers.ToDataUri(".json", map)).Append('\n');
            }
            else
            {
                SourceMap = map;

                if (options.SourceMaps == SourceMapMode.Linked)
                {
                    code.Append("\n//# sourceMappingURL=").Append(GetFileName()).Append(".map\n");
                }
            }
        }

        VerifyOutput(code);

        if (signature is not null)
        {
            var map = SourceMap ?? [];
            _context.RenderCache?.Put(Root.Key, signature, [.. BitConverter.GetBytes(map.Length), .. map, .. Encode(code).ToArray()]);
        }

        return code;
    }

    /// <summary>
    /// Picks the format for something that is started by its URL, which has nothing to do
    /// with how the modules of the page are loaded. For the web that is a plain script if
    /// possible: it works for everyone who does not ask for <c>type: "module"</c>.
    /// </summary>
    private JsModuleFormat GetStandaloneFormat(OutputOptions options)
    {
        switch (_context.Platform)
        {
            case NodePlatform:
                return JsModuleFormats.For(options.Format == ModuleFormat.Esm ? ModuleFormat.Esm : ModuleFormat.CommonJs, options.PublicPath);
            case DenoPlatform:
                return JsModuleFormats.For(ModuleFormat.Esm, options.PublicPath);
            default:
                return Root.IsModuleScript || NeedsModuleSyntax()
                    ? JsModuleFormats.For(ModuleFormat.Esm, options.PublicPath)
                    : new ScriptModuleFormat { PublicPath = options.PublicPath };
        }
    }

    /// <summary>Tells whether the bundle does something that only an ES module can do.</summary>
    private bool NeedsModuleSyntax()
    {
        var fragments = Items.Select(m => _context.JsFragments.GetValueOrDefault(m)).OfType<JsFragment>().ToList();

        if (fragments.Any(m => m is JsExternalFragment || m.HasTopLevelAwait || m.Ast.Body.Any(statement => IsProvided(m, statement))))
        {
            return true;
        }

        // Without a hint what it is for, someone might `import()` it by its URL.
        return !Root.IsPlainScript
            && (_context.Links.Get(Root) is { Exports.Count: > 0 } or { Stars.Count: > 0 }
                || fragments.Any(m => m.Ast.Source.Contains("import.meta", StringComparison.Ordinal)));

        static bool IsProvided(JsFragment fragment, Ast.Statement statement) => statement
            is Ast.ImportDeclaration { TypeOnly: false } or Ast.ExportNamedDeclaration { Source: not null, TypeOnly: false } or Ast.ExportAllDeclaration
            && !fragment.Replacements.ContainsKey(statement);
    }

    private bool EscapesSeparators => _context.Target.Missing.HasFlag(SyntaxFeatures.SeparatorsInStrings);

    /// <summary>
    /// Prepends this bundle's head: the <c>--banner</c> text (entry bundles only —
    /// shared split chunks are skipped) followed by any collected legal comments
    /// (<see cref="LicenseMode.Preamble"/>). When a source map is being built, its
    /// mappings are shifted down by the number of lines the head adds so positions
    /// stay accurate.
    /// </summary>
    private StringBuilder ApplyPreamble(StringBuilder code, OutputOptions options, SourceMapBuilder? builder = null)
    {
        var head = new StringBuilder();

        if (!IsShared && !string.IsNullOrEmpty(options.Banner))
        {
            head.Append(options.Banner).Append('\n');
        }

        if (options.Licenses == LicenseMode.Preamble)
        {
            foreach (var comment in CollectLegalComments())
            {
                head.Append(comment).Append('\n');
            }
        }

        if (head.Length == 0)
        {
            return code;
        }

        var headText = head.ToString();

        if (builder is not null)
        {
            var lines = 0;
            foreach (var c in headText)
            {
                if (c == '\n')
                {
                    lines++;
                }
            }

            builder.PrependGeneratedLines(lines);
        }

        return code.Insert(0, headText);
    }

    /// <summary>Collects the deduplicated legal comments from this bundle's own
    /// modules (their pre-transform source), preserving their order of appearance.</summary>
    private IEnumerable<string> CollectLegalComments()
    {
        var seen = new HashSet<string>(System.StringComparer.Ordinal);

        foreach (var node in Items)
        {
            if (_context.JsFragments.TryGetValue(node, out var fragment)
                && fragment.Ast.Source is { Length: > 0 } source)
            {
                foreach (var comment in LicenseCollector.ExtractLegalComments(source))
                {
                    if (seen.Add(comment))
                    {
                        yield return comment;
                    }
                }
            }
        }
    }

    /// <summary>The shared chunks this bundle needs, in the order of their names (the
    /// bundles themselves are kept in no particular one).</summary>
    private List<Bundle> GetSharedBundles()
    {
        var items = new HashSet<GraphNode>(Items);
        return [.. _context.Bundles.Values
            .Where(m => m.IsShared && m != this && items.Contains(m.Root))
            .OrderBy(m => m.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Opt-in self-check (set <c>NETPACK_VERIFY=1</c>): re-parses the generated
    /// bundle and reports the first location where it is not valid JavaScript.
    /// This turns a silently broken bundle into an actionable message pointing at
    /// the exact construct the printer mis-emitted.
    /// </summary>
    private void VerifyOutput(StringBuilder text)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NETPACK_VERIFY")))
        {
            return;
        }

        var code = text.ToString();

        var options = new ParserOptions { Tolerant = true, Jsx = false, TypeScript = false };
        var reparsed = Parser.ParseModule(code, GetFileName(), options);

        if (reparsed.Diagnostics.Count == 0)
        {
            return;
        }

        var first = reparsed.Diagnostics[0];
        Console.Error.Write("[netpack] ");
        Console.Error.Write(first.FormatWithSource(code, GetFileName()));

        if (reparsed.Diagnostics.Count > 1)
        {
            Console.Error.WriteLine("[netpack]   ... and {0} more issue(s)", reparsed.Diagnostics.Count - 1);
        }
    }

    private static Ast.StringLiteral MakeString(string text) => new(text, text);

    internal sealed partial class JsxToJavaScriptTranspiler(JsBundle bundle, JsModuleFormat format, OutputOptions options) : Ast.AstRewriter
    {
        private readonly JsBundle _bundle = bundle;
        private readonly bool _reloading = options.IsReloading;
        private readonly JsModuleFormat _format = format;
        private readonly OutputOptions _options = options;
        private JsFragment _current = null!;

        public Ast.SourceFile Transpile()
        {
            var context = _bundle._context;
            var fragments = context.JsFragments;
            var imports = _bundleImports;
            var modules = new List<(ModuleLink Link, JsFragment Fragment)>(_bundle.Items.Length);
            var trailer = new List<Ast.Statement>();
            var referenced = _bundle.GetSharedBundles();
            var sharedNames = new List<string>();
            var duplicates = new List<ModuleLink>();

            foreach (var reference in referenced)
            {
                var name = $"__s{sharedNames.Count}";
                imports.Add(_format.ImportSharedBundle(new Ast.Identifier(name), reference));
                sharedNames.Add(name);
            }

            foreach (var node in _bundle.Items)
            {
                if (!fragments.TryGetValue(node, out var fragment) || _links.Get(node) is not { } link)
                {
                    continue;
                }

                if (_links.Duplicates.Contains(node))
                {
                    fragment = fragment.Copy();

                    if (_links.Shared.Contains(node) && !_bundle.IsStandalone)
                    {
                        duplicates.Add(link);
                    }
                }

                modules.Add((link, fragment));
            }

            var registrations = LowerModules(modules);

            // const __m = { 0: (module, exports, require) => { … }, 1: … };
            var registry = new Ast.VariableStatement(Ast.VariableKind.Const, new List<Ast.VariableDeclarator>
            {
                new Ast.VariableDeclarator(new Ast.Identifier(Registry), new Ast.ObjectExpression(registrations)),
            });

            if (_bundle.IsShared)
            {
                trailer.AddRange(_format.ExportRegistry(new Ast.Identifier(Registry)));
            }
            else if (_links.Get(_bundle.Root) is { } root)
            {
                trailer.AddRange(_format.ExportRoot(LoadRoot(root), GetRootExports(root)));
            }

            var nativeRequire = ResolveNativeRequire(referenced);

            // For ESM output the createRequire binding is hoisted with the other
            // imports (an ESM import can't sit after the registry statement); the
            // runtime then just calls it.
            if (nativeRequire == JsRuntime.NativeRequire.CreateRequire)
            {
                imports.Add(new Ast.ImportDeclaration(
                    new List<Ast.ImportSpecifierBase>
                    {
                        new Ast.ImportSpecifier(new Ast.Identifier("createRequire"), new Ast.Identifier("createRequire"), false),
                    },
                    MakeString("node:module"), false));
            }

            var runtime = BuildRuntime(sharedNames, nativeRequire, GetHelpers(referenced));

            if (duplicates.Count > 0)
            {
                runtime.InsertRange(0, FormatSupport.Parse(JsRuntime.ShareInstances(
                    Hash.Short(string.Concat(duplicates.Select(m => $"{GetId(m.Node)}:{m.Fragment.Ast.Source}\0")), 12),
                    duplicates.Select(m => GetId(m.Node)))));
            }

            // Install the Fast Refresh runtime right after the require runtime and
            // before the entry module executes. This is up to the scripts of the page. What
            // they load on demand comes too late for it.
            if (_reloading && !_bundle.IsShared && context.ReactRefresh && context.ReactRefreshRuntime is { } refreshRuntime
                && referenced.Append(_bundle).Any(m => m.Items.Contains(refreshRuntime)))
            {
                runtime.AddRange(ReactRefresh.BuildSetup(GetId(refreshRuntime)));
            }

            var all = new List<Ast.Statement>(imports.Count + 1 + runtime.Count + trailer.Count);
            all.AddRange(imports);
            all.Add(registry);
            all.AddRange(runtime);
            all.AddRange(trailer);
            var module = new Ast.SourceFile(_bundle.Root.FileName, all, System.Array.Empty<Diagnostic>());
            return _format.Wrap(module);
        }

        /// <summary>
        /// Lowers the modules to the members of the registry. They only depend on each other
        /// by what the link step found out, so this is done in parallel. The exception are
        /// those that add something to the head of the bundle, where the order counts.
        /// </summary>
        private List<Ast.Node> LowerModules(List<(ModuleLink Link, JsFragment Fragment)> modules)
        {
            var members = new Ast.Property?[modules.Count];

            for (var i = 0; i < members.Length; i++)
            {
                if (NeedsBundleHead(modules[i].Fragment))
                {
                    members[i] = LowerModule(modules[i].Link, modules[i].Fragment);
                }
            }

            var ranges = WorkRanges.Split(modules, m => m.Fragment.Ast.Source.Length);

            WorkRanges.Run(ranges, range =>
            {
                // Each one keeps the state of the module it is working on.
                var transpiler = ranges.Count > 1 ? new JsxToJavaScriptTranspiler(_bundle, _format, _options) : this;

                for (var i = range.Start.Value; i < range.End.Value; i++)
                {
                    members[i] ??= transpiler.LowerModule(modules[i].Link, modules[i].Fragment);
                }

                return true;
            });

            return [.. members.OfType<Ast.Property>()];
        }

        private Ast.Property LowerModule(ModuleLink link, JsFragment fragment)
        {
            Begin(link, fragment);
            var id = GetId(link.Node);
            var (body, factorySource) = LowerCached(link.Node);
            var factory = MakeFactoryArrow(body, link.IsAsync);

            // Tag the factory body with the module's source so the printer can
            // attribute generated positions back to the original file.
            ((Ast.BlockStatement)factory.Body).Source = fragment.Ast;

            if (_reloading)
            {
                // Capture the pre-mangle factory source so the dev server can
                // diff and hot-swap this module later.
                _bundle._context.ModuleFactories[id] = factorySource ?? JsPrinter.Print(factory, PrinterOptions.Pretty with { EscapeSeparators = _bundle.EscapesSeparators });
            }

            return new Ast.Property(IdLiteral(id), factory, Ast.PropertyKind.Init, computed: false, shorthand: false, method: false);
        }

        private int GetId(GraphNode node) => _bundle._context.GetModuleId(node);

        /// <summary>Collects what the modules this bundle can run ask from the runtime.
        /// Those of a chunk count, too, as it does not bring a runtime.</summary>
        private RuntimeHelpers GetHelpers(IReadOnlyList<Bundle> referenced)
        {
            var helpers = RuntimeHelpers.None;

            foreach (var node in referenced.Append(_bundle).SelectMany(m => m.Items))
            {
                if (_links.Get(node) is { } link)
                {
                    helpers |= link.Helpers;

                    if (IsMarked(link))
                    {
                        helpers |= RuntimeHelpers.Mark;
                    }
                }
            }

            if (_links.Get(_bundle.Root) is { IsAsync: true } || (_bundle.IsStandalone && _bundle.Items.Any(m => _links.Get(m) is { IsAsync: true })))
            {
                helpers |= RuntimeHelpers.Async;
            }

            return _format.HasRawExternals ? helpers & ~RuntimeHelpers.External : helpers;
        }

        /// <summary>Lowers the current module, or takes what a previous build made of it.</summary>
        private (List<Ast.Statement> Body, string? FactorySource) LowerCached(GraphNode node)
        {
            var cache = _bundle._context.CodegenCache;
            var signature = cache is not null && CanReuse() ? GetSignature(_link) : null;

            if (cache is null || signature is null)
            {
                return (Lower(node), null);
            }

            if (cache.Get(node.Key, signature) is { } entry)
            {
                return (entry.Body, entry.FactorySource);
            }

            var body = Lower(node);
            var source = _reloading ? JsPrinter.Print(MakeFactoryArrow(body, _link.IsAsync), PrinterOptions.Pretty with { EscapeSeparators = _bundle.EscapesSeparators }) : null;
            cache.Put(node.Key, signature, body, source);
            return (body, source);
        }

        private List<Ast.Statement> Lower(GraphNode node)
        {
            var body = _current is JsExternalFragment
                ? LowerExternal(node)
                : _link.IsEsModule
                ? LowerEsModule(_current.Ast.Body)
                : LowerCommonJs(_current);

            // On the web there is no `__dirname`/`__filename`; define them per
            // module (a local `var` naturally shadows the missing global without
            // touching `obj.__dirname` property accesses) so CommonJS packages
            // that reference them don't throw a ReferenceError on load.
            MaybeDefineDirname(node, body);

            // React Fast Refresh: instrument user component modules so their
            // component registrations and accept boundary are in place. Components of Solid
            // look the same, but take care of that themselves.
            if (_reloading && _bundle._context.ReactRefresh && !_current.IsOpaque && !node.FileName.Contains("node_modules"))
            {
                body = ReactRefresh.Instrument(body, GetId(node), _moduleName, _exportsName);
            }

            if (_link.IsEsModule && !_format.IsStrict)
            {
                body.Insert(0, new Ast.ExpressionStatement(MakeString("use strict")));
            }

            return body;
        }

        private List<Ast.Statement> LowerCommonJs(JsFragment fragment)
        {
            var body = new List<Ast.Statement>(fragment.Ast.Body.Count);

            foreach (var statement in fragment.Ast.Body)
            {
                if (statement is not (Ast.EmptyStatement or Ast.TypeOnlyDeclaration))
                {
                    body.Add((Ast.Statement)Visit(statement)!);
                }
            }

            return body;
        }

        /// <summary>
        /// Makes something that is not part of the bundle available as a module:
        /// <c>module.exports = _a1b2c3;</c>, i.e. what was imported at the top.
        /// </summary>
        private List<Ast.Statement> LowerExternal(GraphNode node)
        {
            var local = new Ast.Identifier($"_{Hash.Short(node.Key)}");
            _bundleImports.Add(_format.ImportExternal(local, node.FileName, node.Attributes));
            var exports = new Ast.MemberExpression(new Ast.Identifier("module"), new Ast.Identifier("exports"), false, false);
            var value = _format.HasRawExternals ? new Ast.Identifier(local.Name) : (Ast.Expression)RuntimeCall("x", new Ast.Identifier(local.Name));
            return [new Ast.ExpressionStatement(new Ast.AssignmentExpression(TokenKind.Equals, exports, value))];
        }

        private Ast.Expression LoadRoot(ModuleLink root)
        {
            var id = IdLiteral(GetId(root.Node));
            var require = new Ast.Identifier(Require);

            if (!root.IsAsync)
            {
                return new Ast.CallExpression(require, [id], false);
            }

            var load = new Ast.CallExpression(new Ast.MemberExpression(require, new Ast.Identifier("a"), false, false), [id], false);
            return _format.CanAwait ? new Ast.AwaitExpression(load) : load;
        }

        private RootExports GetRootExports(ModuleLink root)
        {
            if (!root.HasKnownExports)
            {
                return new RootExports(false, [], []);
            }

            var provided = new List<string>();
            FindProvidedStars(root, provided, []);
            return new RootExports(true, _links.GetExportNames(root.Node, out _), provided);
        }

        // Nobody knows the names behind `export * from "react"` if that is an external.
        private void FindProvidedStars(ModuleLink link, List<string> names, HashSet<GraphNode> seen)
        {
            if (StackGuard.IsLow)
            {
                StackGuard.Continue(static m => m.self.FindProvidedStars(m.link, m.names, m.seen), (self: this, link, names, seen));
                return;
            }

            if (!seen.Add(link.Node))
            {
                return;
            }

            foreach (var statement in link.Fragment.Ast.Body)
            {
                if (statement is Ast.ExportAllDeclaration { Exported: null } all)
                {
                    if (!link.Fragment.Replacements.TryGetValue(all, out var target))
                    {
                        names.Add(all.Source.Value);
                    }
                    else if (_links.Get(target) is { } next)
                    {
                        if (next.Fragment is JsExternalFragment)
                        {
                            names.Add(target.FileName);
                        }
                        else
                        {
                            FindProvidedStars(next, names, seen);
                        }
                    }
                }
            }
        }

        private static Ast.NumericLiteral IdLiteral(int id) => new(id.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // -- registry + runtime --------------------------------------------

        private Ast.ArrowFunctionExpression MakeFactoryArrow(List<Ast.Statement> body, bool isAsync)
        {
            var parameters = new List<Ast.Parameter>
            {
                Param(new Ast.Identifier(_moduleName)),
                Param(new Ast.Identifier(_exportsName)),
                Param(new Ast.Identifier(_requireName)),
            };
            return new Ast.ArrowFunctionExpression(parameters, new Ast.BlockStatement(body), isAsync);
        }

        /// <summary>Builds the runtime prelude by writing it as ordinary JS and
        /// parsing it, so the printer and mangler treat it like any other code
        /// (its locals get shortened; the module-scope <c>__r</c>/<c>__m</c> stay).</summary>
        private List<Ast.Statement> BuildRuntime(IReadOnlyList<string> sharedNames, JsRuntime.NativeRequire nativeRequire, RuntimeHelpers helpers)
        {
            var source = JsRuntime.Build(_bundle.IsShared, sharedNames, _reloading, nativeRequire, helpers);
            if (source.Length == 0)
            {
                return new List<Ast.Statement>();
            }
            var options = new ParserOptions { Tolerant = true, Jsx = false, TypeScript = false };
            var module = Parser.ParseModule(source, "netpack:runtime", options);
            return new List<Ast.Statement>(module.Body);
        }

        /// <summary>
        /// Picks the runtime's dynamic-<c>require</c> fallback for this bundle: only
        /// when the bundle actually left a dynamic <c>require</c> in place and the
        /// target platform provides a real require — ambient for CommonJS output (which
        /// UMD is, too, on such a platform), a synthesized <c>createRequire</c> for ESM.
        /// The web and SystemJS output get none.
        /// </summary>
        private JsRuntime.NativeRequire ResolveNativeRequire(IReadOnlyList<Bundle> referenced)
        {
            if (_bundle.IsShared || !_bundle._context.Platform.SupportsNativeRequire)
            {
                return JsRuntime.NativeRequire.None;
            }

            var fragments = _bundle._context.JsFragments;
            var hasDynamicRequire = referenced.Append(_bundle).SelectMany(m => m.Items).Any(
                node => fragments.TryGetValue(node, out var fragment) && fragment.HasDynamicRequire);

            if (!hasDynamicRequire)
            {
                return JsRuntime.NativeRequire.None;
            }

            return _options.Format switch
            {
                ModuleFormat.CommonJs or ModuleFormat.Umd => JsRuntime.NativeRequire.Ambient,
                ModuleFormat.Esm => JsRuntime.NativeRequire.CreateRequire,
                _ => JsRuntime.NativeRequire.None,
            };
        }

        /// <summary>
        /// Defines <c>__dirname</c>/<c>__filename</c> at the top of a module's factory
        /// body on the web (where the runtime provides neither), using the module's
        /// path under a root-relative virtual scheme. Only injected when the module's
        /// source actually mentions the identifier, and as a <c>var</c> so a module
        /// that happens to declare its own doesn't hit a redeclaration error.
        /// </summary>
        private void MaybeDefineDirname(GraphNode node, List<Ast.Statement> body)
        {
            var shims = _bundle._context.Platform.ShimDirname;

            // An ES module file does not have them on Node either.
            if ((!shims && _options.Format != ModuleFormat.Esm) || _current.Ast.Source is not { Length: > 0 } source)
            {
                return;
            }

            var wantsDirname = Wants("__dirname");
            var wantsFilename = Wants("__filename");
            if (!wantsDirname && !wantsFilename)
            {
                return;
            }

            if (!shims)
            {
                // CommonJS code in ESM output: the location of the bundle.
                body.Insert(0, new Ast.VariableStatement(Ast.VariableKind.Var, new[] { "dirname", "filename" }
                    .Where(name => name == "dirname" ? wantsDirname : wantsFilename)
                    .Select(name => new Ast.VariableDeclarator(new Ast.Identifier($"__{name}"),
                        new Ast.MemberExpression(new Ast.MetaProperty("import", "meta"), new Ast.Identifier(name), false, false)))
                    .ToList()));
                return;
            }

            // Many ES modules bring their own: `const __dirname = dirname(…)`
            bool Wants(string name) => source.Contains(name, System.StringComparison.Ordinal) && !IsTaken(name);

            var relative = System.IO.Path.GetRelativePath(_bundle._context.Root, node.FileName).Replace('\\', '/');
            var filename = "/" + relative;
            var slash = filename.LastIndexOf('/');
            var dirname = slash <= 0 ? "/" : filename[..slash];

            var declarators = new List<Ast.VariableDeclarator>();
            if (wantsDirname)
            {
                declarators.Add(new Ast.VariableDeclarator(new Ast.Identifier("__dirname"), MakeString(dirname)));
            }
            if (wantsFilename)
            {
                declarators.Add(new Ast.VariableDeclarator(new Ast.Identifier("__filename"), MakeString(filename)));
            }

            body.Insert(0, new Ast.VariableStatement(Ast.VariableKind.Var, declarators));
        }

        private static Ast.Parameter Param(Ast.Identifier id) => new(id, null, false);

        // -- constant folding ----------------------------------------------

        protected override Ast.Node VisitIfStatement(Ast.IfStatement node)
        {
            if (node.Test is Ast.BinaryExpression be && be.Left is Ast.StringLiteral left && be.Right is Ast.StringLiteral right)
            {
                if ((be.Operator == TokenKind.EqualsEqualsEquals && left.Value == right.Value) ||
                    (be.Operator == TokenKind.ExclamationEqualsEquals && left.Value != right.Value))
                {
                    return Visit(Constants.Select(node, isTrue: true))!;
                }
                if ((be.Operator == TokenKind.EqualsEqualsEquals && left.Value != right.Value) ||
                    (be.Operator == TokenKind.ExclamationEqualsEquals && left.Value == right.Value))
                {
                    return Visit(Constants.Select(node, isTrue: false))!;
                }
            }

            return base.VisitIfStatement(node);
        }

        // -- import / require rewriting ------------------------------------

        protected override Ast.Node VisitImportExpression(Ast.ImportExpression node)
        {
            return _current.Replacements.TryGetValue(node, out var target)
                ? LowerDynamicImport(target, node.Options)
                : base.VisitImportExpression(node);
        }

        protected override Ast.Node VisitNewExpression(Ast.NewExpression node)
        {
            return _current.Replacements.TryGetValue(node, out var target)
                ? LowerUrl(target, node.Arguments[0])
                : base.VisitNewExpression(node);
        }

        protected override Ast.Node VisitMemberExpression(Ast.MemberExpression node)
        {
            // Shim the standard `import.meta.hot` API onto the factory's `module`
            // parameter: `import.meta.hot` -> `module.hot`. In dev this resolves to
            // the HMR record; in production `module.hot` is undefined, so
            // `import.meta.hot?.accept(...)` is a harmless no-op.
            if (!node.Computed
                && node.Property is Ast.Identifier { Name: "hot" }
                && node.Object is Ast.MetaProperty { Meta: "import", Property: "meta" })
            {
                return new Ast.MemberExpression(new Ast.Identifier(_moduleName), new Ast.Identifier("hot"), false, false);
            }

            // `if (require.main === module)` asks whether the module is what was started.
            if (!node.Computed
                && node.Object is Ast.Identifier { Name: "require" }
                && node.Property is Ast.Identifier { Name: "main" }
                && _bundle is { IsPrimary: true }
                && _bundle.Root == _link.Node)
            {
                return new Ast.Identifier(_moduleName);
            }

            if (!node.Computed && node.Object is Ast.MetaProperty { Meta: "import", Property: "meta" } && node.Property is Ast.Identifier meta)
            {
                return _format.ImportMeta(meta.Name) ?? base.VisitMemberExpression(node);
            }

            return base.VisitMemberExpression(node);
        }

        protected override Ast.Node Dispatch(Ast.Node node) => node switch
        {
            // Outside of functions, `this` is what a CommonJS module exports, but nothing in
            // an ES module. A factory is an arrow function, so it would be that of the bundle.
            Ast.ThisExpression when _functions == 0 => _link.IsEsModule
                ? new Ast.UnaryExpression(TokenKind.VoidKeyword, new Ast.NumericLiteral("0"))
                : new Ast.Identifier(_exportsName),
            Ast.MetaProperty { Meta: "import", Property: "meta" } => _format.ImportMeta(null) ?? node,
            _ => base.Dispatch(node),
        };

        // Nesting of functions (and alike) that have a `this` of their own.
        private int _functions;

        protected override Ast.Node VisitFunctionDeclaration(Ast.FunctionDeclaration node)
        {
            _functions++;
            var result = base.VisitFunctionDeclaration(node);
            _functions--;
            return result;
        }

        protected override Ast.Node VisitFunctionExpression(Ast.FunctionExpression node)
        {
            _functions++;
            var result = base.VisitFunctionExpression(node);
            _functions--;
            return result;
        }

        protected override Ast.Node VisitStaticBlock(Ast.StaticBlock node)
        {
            _functions++;
            var result = base.VisitStaticBlock(node);
            _functions--;
            return result;
        }

        protected override Ast.Node VisitPropertyDefinition(Ast.PropertyDefinition node)
        {
            if (node.Computed)
            {
                node.Key = Visit(node.Key)!;
            }

            foreach (var decorator in node.Decorators)
            {
                Visit(decorator);
            }

            _functions++;
            node.Value = (Ast.Expression?)Visit(node.Value);
            _functions--;
            return node;
        }

        protected override Ast.Node VisitCallExpression(Ast.CallExpression node)
        {
            if (node.Callee is Ast.Identifier ident && node.Arguments.Count == 1 && ident.Name == "require" &&
                _current.Replacements.TryGetValue(node, out var reference))
            {
                return Resolve(reference).Load();
            }

            return base.VisitCallExpression(node);
        }

        // -- JSX lowering --------------------------------------------------

        protected override Ast.Node VisitJsxElement(Ast.JsxElement node)
        {
            var elementNameArg = JsxNames.GetExpression(node.OpeningElement.Name);

            Ast.Expression attributesArg;
            if (node.OpeningElement.Attributes.Count > 0)
            {
                var properties = new List<Ast.Node>(node.OpeningElement.Attributes.Count);
                foreach (var attribute in node.OpeningElement.Attributes)
                {
                    if (attribute is Ast.JsxSpreadAttribute spread)
                    {
                        properties.Add(new Ast.SpreadElement((Ast.Expression)Visit(spread.Argument)!));
                    }
                    else if (attribute is Ast.JsxAttribute attr)
                    {
                        properties.Add(ConvertAttribute(attr));
                    }
                }
                attributesArg = new Ast.ObjectExpression(properties);
            }
            else
            {
                attributesArg = new Ast.NullLiteral();
            }

            var children = node.OpeningElement.SelfClosing
                ? new List<Ast.Expression>()
                : ConvertJsxChildren(node.Children);

            return ReactCreateElement(elementNameArg, attributesArg, children);
        }

        protected override Ast.Node VisitJsxFragment(Ast.JsxFragment node)
        {
            var factory = _current?.JsxFragmentFactory ?? "React.Fragment";
            var fragment = BuildQualifiedName(factory);
            var children = ConvertJsxChildren(node.Children);
            return ReactCreateElement(fragment, new Ast.NullLiteral(), children);
        }

        private Ast.Node ConvertAttribute(Ast.JsxAttribute node)
        {
            var attributeName = MakeString(JsxNames.GetText(node.Name));
            Ast.Expression attributeValue = node.Value is null ? new Ast.BooleanLiteral(true) : ConvertJsxAttributeValue(node.Value);
            return new Ast.Property(attributeName, attributeValue, Ast.PropertyKind.Init, false, false, false);
        }

        private Ast.Expression ConvertJsxAttributeValue(Ast.Node value) => value switch
        {
            Ast.JsxExpressionContainer c => c.Expression is null ? new Ast.NullLiteral() : (Ast.Expression)Visit(c.Expression)!,
            Ast.StringLiteral s => MakeString(JsxLiterals.DecodeEntities(s.Value)),
            _ => (Ast.Expression)Visit(value)!,
        };

        // Returns each rendered child as a separate expression. They are passed as
        // individual trailing arguments to the factory (variadic children) rather
        // than as one array — an array child makes React expect `key` props and
        // warn, whereas static children passed positionally do not.
        private List<Ast.Expression> ConvertJsxChildren(IList<Ast.Node> children)
        {
            var elements = new List<Ast.Expression>(children.Count);
            foreach (var child in children)
            {
                var element = ConvertJsxChild(child);
                if (element is not null)
                {
                    elements.Add(element);
                }
            }
            return elements;
        }

        private Ast.Expression? ConvertJsxChild(Ast.Node child) => child switch
        {
            Ast.JsxText t => JsxLiterals.NormalizeText(t.Value) is { } text ? MakeString(text) : null,
            Ast.JsxExpressionContainer c => c.Expression is null ? null : (Ast.Expression)Visit(c.Expression)!,
            Ast.JsxElement or Ast.JsxFragment => (Ast.Expression)Visit(child)!,
            _ => null,
        };

        private Ast.Expression ReactCreateElement(Ast.Expression name, Ast.Expression attributes, IReadOnlyList<Ast.Expression> children)
        {
            var factory = _current?.JsxFactory ?? "React.createElement";
            var callee = BuildQualifiedName(factory);
            var args = new List<Ast.Expression>(children.Count + 2) { name, attributes };
            args.AddRange(children);
            return new Ast.CallExpression(callee, args, false);
        }

        /// <summary>
        /// Builds a (possibly dotted) reference expression from a factory name
        /// such as <c>h</c>, <c>React.createElement</c> or <c>preact.h</c>.
        /// </summary>
        private static Ast.Expression BuildQualifiedName(string dotted)
        {
            if (string.IsNullOrEmpty(dotted))
            {
                dotted = "React.createElement";
            }

            var parts = dotted.Split('.');
            Ast.Expression expression = new Ast.Identifier(parts[0]);

            for (var i = 1; i < parts.Length; i++)
            {
                expression = new Ast.MemberExpression(expression, new Ast.Identifier(parts[i]), false, false);
            }

            return expression;
        }
    }
}
