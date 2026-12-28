namespace NetPack.Graph;

using NetPack.Fragments;
using NetPack.Graph.Bundles;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using GraphNode = NetPack.Graph.Node;

/// <summary>
/// Implements the modes of <c>--css</c>. For these the stylesheets that are imported from
/// JavaScript are combined to one for each script, which is then linked, inlined, exported,
/// or merely written. By default (<see cref="CssMode.Auto"/>) there is no such thing: every
/// module applies its own styles, see <see cref="CssModules"/>.
/// </summary>
internal sealed class CssSheets
{
    private const string Specifier = "netpack-css";

    private readonly BundlerContext _context;
    private readonly Func<GraphNode, List<GraphNode>> _findImports;
    private readonly List<Sheet> _sheets = [];
    private readonly Dictionary<GraphNode, GraphNode> _hashed = [];

    /// <summary>
    /// The styles (in the order of evaluation) that belong to the script <c>Root</c>, which is
    /// a part of the given pages. It is <c>IsLazy</c> if there is something that starts the
    /// script without a page that could take care of the styles.
    /// </summary>
    private sealed record Sheet(GraphNode Root, List<GraphNode> Styles, List<GraphNode> Pages, bool IsLazy);

    public CssSheets(BundlerContext context, Func<GraphNode, List<GraphNode>> findImports)
    {
        _context = context;
        _findImports = findImports;
        Collect();
    }

    /// <summary>Tells whether the module of a stylesheet has to apply it by itself.</summary>
    public bool IsInjected(GraphNode css)
        => _context.CssMode == CssMode.Style && _sheets.Any(m => m.IsLazy && m.Styles.Contains(css));

    /// <summary>Provides the version of a CSS module that has the names its importers use.</summary>
    public void SetHashed(GraphNode css, string text, IReadOnlyList<GraphNode> references, Func<string, AngleSharp.Css.Dom.ICssStyleSheet> parse)
    {
        var node = new GraphNode(css.FileName, css.Bytes) { Loader = "module" };
        var urls = references.Select((m, i) => (Name: CssWriter.GetReferenceName(i), Node: m)).ToDictionary(m => m.Name, m => m.Node);
        _context.CssFragments[node] = new CssFragment(node, parse(text), urls) { ContentHash = Hash.OfContent(css.FileName, text) };
        _hashed[css] = node;
    }

    /// <summary>
    /// Finds out which styles each script has to bring along. Those that are there in any
    /// case, as they belong to the script that loads this one, are left out: having them
    /// twice would also change which rule wins.
    /// </summary>
    private void Collect()
    {
        var bundles = _context.Bundles.Values.OfType<JsBundle>().Where(m => !m.IsStandalone).ToDictionary(m => m.Root);
        var referenced = _context.Modules.Values.SelectMany(m => m.References).ToHashSet();
        var starts = _context.HtmlFragments
            .OrderBy(m => m.Key.FileName, StringComparer.Ordinal)
            .Select(m => (Start: m.Key, IsPage: true, Scripts: m.Value.Replacements.Values.Where(bundles.ContainsKey).Distinct().ToList(), Linked: m.Value.Replacements.Values.Where(_context.CssFragments.ContainsKey)))
            .Concat(bundles.Keys
                .Where(m => bundles[m].IsPrimary || !referenced.Contains(m))
                .OrderBy(m => m.FileName, StringComparer.Ordinal)
                .Select(m => (Start: m, IsPage: false, Scripts: new List<GraphNode> { m }, Linked: Enumerable.Empty<GraphNode>())))
            .ToList();
        var imports = bundles.Keys.ToDictionary(m => m, m => _findImports(m).Where(m => m.Loader is null).ToList());

        if (_context.CssMode == CssMode.Export)
        {
            // Whoever gets the text needs all of it.
            foreach (var script in starts.SelectMany(m => m.Scripts).Distinct())
            {
                var lazy = _context.GetPageModules(script).Where(bundles.ContainsKey).OrderBy(m => m.PostOrderIndex).ThenBy(m => m.FileName, StringComparer.Ordinal);
                _sheets.Add(new Sheet(script, [.. imports[script].Concat(lazy.SelectMany(m => imports[m])).Distinct()], [], true));
            }

            return;
        }

        var present = new Dictionary<GraphNode, HashSet<GraphNode>>();
        var pages = new Dictionary<GraphNode, List<GraphNode>>();
        var lazies = new HashSet<GraphNode>();

        foreach (var (start, isPage, scripts, linked) in starts)
        {
            // A linked stylesheet does not have the names of a CSS module.
            var styles = linked.Where(m => !_context.CssModuleNodes.ContainsKey(m)).ToHashSet();

            foreach (var script in scripts)
            {
                AddPresent(script, styles);
                styles.UnionWith(imports[script]);

                if (!isPage)
                {
                    lazies.Add(script);
                }
                else if (pages.TryGetValue(script, out var known))
                {
                    known.Add(start);
                }
                else
                {
                    pages[script] = [start];
                }
            }

            foreach (var module in _context.GetPageModules(start).Where(m => bundles.ContainsKey(m) && !scripts.Contains(m)))
            {
                AddPresent(module, styles);
                lazies.Add(module);
            }
        }

        foreach (var root in bundles.Keys.OrderBy(m => m.PostOrderIndex).ThenBy(m => m.FileName, StringComparer.Ordinal))
        {
            var styles = present.TryGetValue(root, out var known) ? imports[root].Where(m => !known.Contains(m)).ToList() : imports[root];

            if (styles.Count > 0)
            {
                _sheets.Add(new Sheet(root, styles, pages.GetValueOrDefault(root) ?? [], lazies.Contains(root)));
            }
        }

        void AddPresent(GraphNode script, HashSet<GraphNode> styles)
        {
            if (present.TryGetValue(script, out var others))
            {
                others.IntersectWith(styles);
            }
            else
            {
                present[script] = [.. styles];
            }
        }
    }

    /// <summary>Creates the stylesheets and lets the pages and scripts refer to them. This
    /// requires that <see cref="SetHashed"/> was called for all CSS modules.</summary>
    public void Apply()
    {
        foreach (var sheet in _sheets.Where(m => m.Styles.Count > 0))
        {
            var node = CreateNode(sheet);

            switch (_context.CssMode)
            {
                case CssMode.Export:
                    AddExport(sheet, node);
                    continue;
                case CssMode.Style:
                    break;
                default:
                    _context.Bundles.TryAdd(node, new CssBundle(_context, node, BundleFlags.None));

                    if (_context.CssMode == CssMode.Link && sheet.IsLazy)
                    {
                        AddLink(sheet, node);
                    }

                    break;
            }

            if (_context.CssMode != CssMode.None)
            {
                foreach (var page in sheet.Pages)
                {
                    _context.PageStyles.GetOrAdd(page, _ => []).Add(node);
                }
            }
        }

        if (_context.CssMode == CssMode.Style)
        {
            RemoveInlined();
        }
    }

    private GraphNode CreateNode(Sheet sheet)
    {
        var name = Path.ChangeExtension(sheet.Root.FileName, ".css");
        var node = new GraphNode(name, sheet.Styles.Sum(m => m.Bytes)) { Loader = "sheet", PostOrderIndex = sheet.Root.PostOrderIndex };
        var imports = sheet.Styles.ToDictionary(m => new CssImport("", m.FileName), m => _hashed.GetValueOrDefault(m, m));
        _context.CssFragments[node] = new CssFragment(node, CssWriter.Empty, new Dictionary<string, GraphNode>(), [.. imports.Keys], imports)
        {
            ContentHash = Hash.OfContent(name, string.Join('\n', imports.Values.Select(m => m.Key))),
        };
        return node;
    }

    /// <summary>Stylesheets that are only linked by pages are a part of these now.</summary>
    private void RemoveInlined()
    {
        var used = _context.JsFragments.Values.SelectMany(m => m.Replacements).Where(m => m.Key is NewExpression or ImportExpression).Select(m => m.Value)
            .Concat(_context.HtmlFragments.Values.SelectMany(m => m.Replacements).Where(m => !HtmlBundle.IsStyleSheet(m.Key)).Select(m => m.Value))
            .ToHashSet();

        foreach (var (node, bundle) in _context.Bundles)
        {
            if (bundle is CssBundle { IsPrimary: false } && !used.Contains(node))
            {
                _context.Bundles.TryRemove(node, out _);

                foreach (var page in _context.HtmlFragments.Keys)
                {
                    page.References = [.. page.References.Where(m => m != node)];
                }
            }
        }
    }

    /// <summary>Loads the stylesheet as soon as the script runs.</summary>
    private void AddLink(Sheet sheet, GraphNode css)
    {
        var module = CreateModule(sheet.Root, """
            if (typeof document !== "undefined") {
              const link = document.createElement("link");
              link.rel = "stylesheet";
              link.href = new URL("netpack-css", import.meta.url).href;
              document.head.appendChild(link);
            }
            """, new Dictionary<string, GraphNode> { [Specifier] = css });
        var isCommonJs = _context.JsFragments[sheet.Root].UsesExportsObject;
        Insert(sheet.Root, module, isCommonJs ? $"require(\"{Specifier}\");" : $"import \"{Specifier}\";");
    }

    /// <summary>Makes the text available as <c>styles</c>.</summary>
    private void AddExport(Sheet sheet, GraphNode css)
    {
        var fragment = _context.JsFragments[sheet.Root];

        if (fragment.ExportNames.Contains("styles"))
        {
            Console.Error.WriteLine("[netpack] warning: '{0}' has an export named 'styles' already, so its styles are not exported.", sheet.Root.FileName);
            return;
        }

        var (text, references) = CssWriter.GetText(_context, css);
        var urls = references.Select((m, i) => (Name: CssWriter.GetReferenceName(i), Node: m)).ToDictionary(m => m.Name, m => m.Node);
        var module = CreateModule(sheet.Root, CssModules.GenerateText(text, references.Count), urls);
        Insert(sheet.Root, module, fragment.UsesExportsObject
            ? $"module.exports.styles = require(\"{Specifier}\").styles;"
            : $"export {{ styles }} from \"{Specifier}\";");
    }

    private GraphNode CreateModule(GraphNode root, string code, IReadOnlyDictionary<string, GraphNode> targets)
    {
        var node = new GraphNode($"{root.FileName}?css", code.Length);
        var ast = Parser.ParseModule(code, node.FileName, ParserOptions.ForFile("style.js"));
        var replacements = FindReferences(ast, targets);
        _context.JsFragments[node] = new JsFragment(node, ast, replacements, [])
        {
            ContentHash = Hash.OfContent(node.FileName, code),
        };

        foreach (var target in replacements.Values)
        {
            (target.IsAsset ? node.Children : node.References).Add(target);
        }

        return node;
    }

    private void Insert(GraphNode root, GraphNode module, string code)
    {
        var fragment = _context.JsFragments[root];
        var ast = Parser.ParseModule(code, root.FileName, ParserOptions.ForFile("style.js"));

        foreach (var (reference, target) in FindReferences(ast, new Dictionary<string, GraphNode> { [Specifier] = module }))
        {
            fragment.Replacements[reference] = target;
        }

        // `module.exports` may be replaced at any time, so assigning to it comes last.
        var isLast = code.StartsWith("module.exports", StringComparison.Ordinal);
        var index = isLast ? fragment.Ast.Body.Count : fragment.Ast.Body.TakeWhile(m => m is ExpressionStatement { Expression: StringLiteral }).Count();

        foreach (var statement in ast.Body)
        {
            fragment.Ast.Body.Insert(index++, statement);
        }

        fragment.ContentHash = fragment.ContentHash is { } hash ? Hash.OfContent(hash, code) : null;
        root.Children.Add(module);
    }

    private static Dictionary<Syntax.Ast.Node, GraphNode> FindReferences(SourceFile ast, IReadOnlyDictionary<string, GraphNode> targets)
    {
        var finder = new ReferenceFinder(targets);
        finder.Visit(ast);
        return finder.Result;
    }

    private sealed class ReferenceFinder(IReadOnlyDictionary<string, GraphNode> targets) : AstRewriter
    {
        public Dictionary<Syntax.Ast.Node, GraphNode> Result { get; } = [];

        protected override Syntax.Ast.Node VisitImportDeclaration(ImportDeclaration node)
        {
            Result[node] = targets[node.Source.Value];
            return node;
        }

        protected override Syntax.Ast.Node VisitExportNamedDeclaration(ExportNamedDeclaration node)
        {
            if (node.Source is { } source)
            {
                Result[node] = targets[source.Value];
            }

            return node;
        }

        protected override Syntax.Ast.Node VisitNewExpression(NewExpression node)
        {
            Result[node] = targets[((StringLiteral)node.Arguments[0]).Value];
            return node;
        }

        protected override Syntax.Ast.Node VisitCallExpression(CallExpression node)
        {
            if (node is { Callee: Identifier { Name: "require" }, Arguments: [StringLiteral name] })
            {
                Result[node] = targets[name.Value];
            }

            return base.VisitCallExpression(node);
        }
    }
}
