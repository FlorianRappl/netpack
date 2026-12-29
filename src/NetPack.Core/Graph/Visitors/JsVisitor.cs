namespace NetPack.Graph.Visitors;

using NetPack.Fragments;
using NetPack.Graph.Bundles;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using GraphNode = NetPack.Graph.Node;
using AstNode = NetPack.Syntax.Ast.Node;
using static NetPack.Helpers;

/// <summary>
/// Walks a parsed module to discover its dependencies (static imports,
/// re-exports, dynamic <c>import()</c> and CommonJS <c>require()</c>) and to
/// collect the module's export names. Dead branches guarded by constant string
/// comparisons (e.g. <c>process.env.NODE_ENV</c> after substitution) are not
/// traversed, so their dependencies are not pulled into the graph.
///
/// As it sees the whole module, it also notes what decides how the module can be
/// linked later on, e.g. which of its bindings change over time.
/// </summary>
class JsVisitor(
    Bundle bundle,
    GraphNode current,
    Func<Bundle?, GraphNode, string, ReferenceOptions, Task<GraphNode?>> report,
    Func<GraphNode, string, string, IReadOnlyList<(string Key, string Specifier)>>? glob = null,
    Func<Bundle?, GraphNode, string, ReferenceOptions, Task<GraphNode?>>? reportRequire = null) : AstRewriter
{
    private readonly Func<Bundle?, GraphNode, string, ReferenceOptions, Task<GraphNode?>> _reportRequire = reportRequire ?? report;
    private readonly Func<Bundle?, GraphNode, string, ReferenceOptions, Task<GraphNode?>> _report = report;
    private readonly Func<GraphNode, string, string, IReadOnlyList<(string Key, string Specifier)>>? _glob = glob;
    private readonly Bundle _bundle = bundle;
    private readonly GraphNode _current = current;
    private readonly List<string> _exportNames = [];
    private readonly List<AstNode> _elements = [];
    private readonly List<Task<GraphNode?>> _tasks = [];
    private readonly HashSet<AstNode> _scripts = [];
    private readonly HashSet<string> _assigned = new(StringComparer.Ordinal);
    private HashSet<string>? _initializedVars;
    private bool _hasDynamicRequire;
    private readonly List<CallExpression> _computedRequires = [];
    // Whoever asks for it knows that there might be none.
    private bool _checksRequire;
    private bool _hasTopLevelAwait;
    private bool _usesExportsObject;
    private bool _isEsModule;
    private ImportExpression? _caught;
    // Nesting of functions, and of those among them that bind their own `require`.
    private int _functions;
    private int _ownRequires;
    // Nesting of `try` blocks whose errors are caught.
    private int _attempts;

    /// <summary>Whether the module is a JSON file (see <see cref="JsFragment.IsJson"/>).</summary>
    public bool IsJson { get; init; }

    public async Task<JsFragment> FindChildren(SourceFile ast)
    {
        foreach (var statement in ast.Body)
        {
            _isEsModule |= IsModuleSyntax(statement);
        }

        if (DeclaresRequire(ast.Body))
        {
            // e.g. `const require = createRequire(import.meta.url)`
            _ownRequires++;
        }

        Visit(ast);
        var nodes = await Task.WhenAll(_tasks);
        var replacements = GetReplacements(nodes, _elements);
        return new JsFragment(_current, ast, replacements, [.. _exportNames])
        {
            HasDynamicRequire = _hasDynamicRequire || HasUnresolvedRequire(nodes),
            HasTopLevelAwait = _hasTopLevelAwait,
            UsesExportsObject = _usesExportsObject,
            AssignedNames = _assigned,
            ComputedRequires = _checksRequire ? [] : _computedRequires,
            IsJson = IsJson,
        };
    }

    // Usually for something optional, whose absence is handled by the module.
    private bool HasUnresolvedRequire(GraphNode?[] nodes)
    {
        for (var i = 0; i < nodes.Length; i++)
        {
            if (nodes[i] is null && _elements[i] is CallExpression)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True for the statements that make a file an ES module.</summary>
    internal static bool IsModuleSyntax(Statement statement)
        => statement is ImportDeclaration or ExportNamedDeclaration or ExportDefaultDeclaration or ExportAllDeclaration;

    private static bool DeclaresRequire(IList<Statement> body)
    {
        foreach (var statement in body)
        {
            var declares = statement switch
            {
                VariableStatement variable => variable.Declarations.Any(d => d.Id is Identifier { Name: "require" }),
                FunctionDeclaration function => function.Id?.Name == "require",
                ImportDeclaration import => import.Specifiers.Any(s => s.Local.Name == "require"),
                _ => false,
            };

            if (declares)
            {
                return true;
            }
        }

        return false;
    }

    // -- facts for linking -------------------------------------------------

    private void EnterFunction(IList<Parameter> parameters)
    {
        _functions++;

        if (HasRequireParameter(parameters))
        {
            _ownRequires++;
        }
    }

    private void LeaveFunction(IList<Parameter> parameters)
    {
        _functions--;

        if (HasRequireParameter(parameters))
        {
            _ownRequires--;
        }
    }

    // Packages that ship already bundled come with functions like this one:
    // `function (require, module, exports) { var a = require("./a"); … }`
    private static bool HasRequireParameter(IList<Parameter> parameters)
    {
        foreach (var parameter in parameters)
        {
            if (parameter.Pattern is Identifier { Name: "require" })
            {
                return true;
            }
        }

        return false;
    }

    protected override AstNode VisitFunctionDeclaration(FunctionDeclaration node)
    {
        EnterFunction(node.Parameters);
        base.VisitFunctionDeclaration(node);
        LeaveFunction(node.Parameters);
        return node;
    }

    protected override AstNode VisitFunctionExpression(FunctionExpression node)
    {
        EnterFunction(node.Parameters);
        base.VisitFunctionExpression(node);
        LeaveFunction(node.Parameters);
        return node;
    }

    protected override AstNode VisitArrowFunctionExpression(ArrowFunctionExpression node)
    {
        EnterFunction(node.Parameters);
        base.VisitArrowFunctionExpression(node);
        LeaveFunction(node.Parameters);
        return node;
    }

    protected override AstNode VisitAwaitExpression(AwaitExpression node)
    {
        _hasTopLevelAwait |= _functions == 0;
        return base.VisitAwaitExpression(node);
    }

    protected override AstNode VisitForOfStatement(ForOfStatement node)
    {
        _hasTopLevelAwait |= node.Await && _functions == 0;
        MarkLoopTarget(node.Left);
        return base.VisitForOfStatement(node);
    }

    protected override AstNode VisitForInStatement(ForInStatement node)
    {
        MarkLoopTarget(node.Left);
        return base.VisitForInStatement(node);
    }

    protected override AstNode VisitAssignmentExpression(AssignmentExpression node)
    {
        MarkAssigned(node.Left);
        return base.VisitAssignmentExpression(node);
    }

    protected override AstNode VisitUpdateExpression(UpdateExpression node)
    {
        MarkAssigned(node.Argument);
        return base.VisitUpdateExpression(node);
    }

    protected override AstNode VisitVariableStatement(VariableStatement node)
    {
        if (_isEsModule && node.DeclarationKind == VariableKind.Var)
        {
            foreach (var declarator in node.Declarations)
            {
                // `var a = 1; … var a = 2;` is a declaration and an assignment.
                if (declarator is { Init: not null, Id: Identifier id } && !(_initializedVars ??= new(StringComparer.Ordinal)).Add(id.Name))
                {
                    _assigned.Add(id.Name);
                }
            }
        }

        return base.VisitVariableStatement(node);
    }

    protected override AstNode VisitMemberExpression(MemberExpression node)
    {
        if (node.Object is Identifier { Name: "exports" } || node is { Computed: false, Object: Identifier { Name: "module" }, Property: Identifier { Name: "exports" } })
        {
            _usesExportsObject = true;
        }

        // `require.resolve(…)` and `require.cache` belong to the environment.
        if (_ownRequires == 0 && node is { Computed: false, Object: Identifier { Name: "require" }, Property: Identifier { Name: not "main" } })
        {
            _hasDynamicRequire = true;
        }

        if (node.Computed)
        {
            return base.VisitMemberExpression(node);
        }

        // `require.main` is known, and the others have been noted above.
        node.Object = node.Object is Identifier ? node.Object : Ex(node.Object);
        return node;
    }

    private void MarkLoopTarget(AstNode target)
    {
        if (target is VariableStatement { DeclarationKind: VariableKind.Var } variable)
        {
            foreach (var declarator in variable.Declarations)
            {
                MarkAssigned(declarator.Id);
            }
        }
        else if (target is Expression)
        {
            MarkAssigned(target);
        }
    }

    // Goes by name alone, i.e. it also takes in local variables that are called the
    // same. That only makes an import follow a binding which does not change.
    private void MarkAssigned(AstNode target)
    {
        if (_isEsModule)
        {
            BindingNames.Collect(target, _assigned);
        }
    }

    protected override AstNode VisitIfStatement(IfStatement node)
    {
        if (node.Test is BinaryExpression be && be.Left is StringLiteral left && be.Right is StringLiteral right)
        {
            if ((be.Operator == TokenKind.EqualsEqualsEquals && left.Value == right.Value) ||
                (be.Operator == TokenKind.ExclamationEqualsEquals && left.Value != right.Value))
            {
                Visit(node.Consequent);
                return node;
            }
            if ((be.Operator == TokenKind.EqualsEqualsEquals && left.Value != right.Value) ||
                (be.Operator == TokenKind.ExclamationEqualsEquals && left.Value == right.Value))
            {
                if (node.Alternate is not null)
                {
                    Visit(node.Alternate);
                }
                return node;
            }
        }

        return base.VisitIfStatement(node);
    }

    protected override AstNode VisitTryStatement(TryStatement node)
    {
        // Packages look for optional dependencies like this.
        if (node.Handler is null)
        {
            return base.VisitTryStatement(node);
        }

        _attempts++;
        node.Block = Ch(node.Block);
        _attempts--;
        node.Handler = Ch(node.Handler);
        node.Finalizer = ChOpt(node.Finalizer);
        return node;
    }

    protected override AstNode VisitExportAllDeclaration(ExportAllDeclaration node)
    {
        _elements.Add(node);
        _tasks.Add(_report(_bundle, _current, node.Source.Value, new() { Attributes = node.Attributes, HasNames = true }));
        return base.VisitExportAllDeclaration(node);
    }

    protected override AstNode VisitImportDeclaration(ImportDeclaration node)
    {
        // `import type ...` (or an import whose every specifier is an individual
        // `type` import) has no runtime module to load — it is erased at print
        // time, so it must not be resolved or bundled (mirrors the Astro/Vue SFC
        // handling of type-only imports).
        if (node.TypeOnly || IsAllTypeOnly(node))
        {
            return base.VisitImportDeclaration(node);
        }

        _elements.Add(node);
        // A bare import can request an image variant via a query string, e.g.
        // `import img from './logo.png?width=200&height=100'` — parsed centrally
        // in Traverse.InnerProcess (which also strips it before resolving the
        // file), so nothing extra is passed here.
        var hasNames = node.Specifiers.Any(m => m is not ImportDefaultSpecifier && m is not ImportSpecifier { Imported: Identifier { Name: "default" } });
        _tasks.Add(_report(_bundle, _current, node.Source.Value, new() { Attributes = node.Attributes, HasNames = hasNames }));
        return base.VisitImportDeclaration(node);
    }

    /// <summary>True when an import has specifiers and every one is a
    /// member-level <c>type</c> import (so nothing runtime is actually imported).</summary>
    private static bool IsAllTypeOnly(ImportDeclaration node)
    {
        if (node.Specifiers.Count == 0)
        {
            return false;
        }

        foreach (var specifier in node.Specifiers)
        {
            if (specifier is not ImportSpecifier { TypeOnly: true })
            {
                return false;
            }
        }

        return true;
    }

    protected override AstNode VisitExportDefaultDeclaration(ExportDefaultDeclaration node)
    {
        _exportNames.Add("default");
        return base.VisitExportDefaultDeclaration(node);
    }

    protected override AstNode VisitExportNamedDeclaration(ExportNamedDeclaration node)
    {
        // `export type { ... }` (optionally `from '...'`) is type-only — no runtime
        // re-export, no module to resolve.
        if (node.TypeOnly)
        {
            return base.VisitExportNamedDeclaration(node);
        }

        if (node.Source is not null)
        {
            _elements.Add(node);
            var hasNames = node.Specifiers.Any(m => m.Local is not Identifier { Name: "default" });
            _tasks.Add(_report(_bundle, _current, node.Source.Value, new() { Attributes = node.Attributes, HasNames = hasNames }));
        }

        foreach (var specifier in node.Specifiers)
        {
            if (specifier.TypeOnly)
            {
                continue;
            }

            if (specifier.Exported is Identifier ident)
            {
                _exportNames.Add(ident.Name);
            }
            else if (specifier.Exported is StringLiteral lit)
            {
                _exportNames.Add(lit.Value);
            }
        }

        if (node.Declaration is not null)
        {
            foreach (var name in GetDeclarationExportNames(node.Declaration))
            {
                _exportNames.Add(name);
            }
        }

        return base.VisitExportNamedDeclaration(node);
    }

    private static IEnumerable<string> GetDeclarationExportNames(Statement declaration)
    {
        switch (declaration)
        {
            case VariableStatement variable:
                var names = new List<string>();
                foreach (var d in variable.Declarations)
                {
                    BindingNames.Collect(d.Id, names);
                }
                foreach (var name in names)
                {
                    yield return name;
                }
                break;
            case FunctionDeclaration func when func.Id is not null:
                yield return func.Id.Name;
                break;
            case ClassDeclaration cls when cls.Id is not null:
                yield return cls.Id.Name;
                break;
        }
    }

    protected override AstNode VisitImportExpression(ImportExpression node)
    {
        if (StaticString(node.Source) is { } specifier)
        {
            _elements.Add(node);
            _tasks.Add(_report(null, _current, specifier, new() { Attributes = GetAttributes(node.Options), IsOptional = _attempts > 0 || _caught == node }));
            return base.VisitImportExpression(node);
        }

        // A "context" import — `import(`./dir/${x}.ext`)` — a relative template with
        // a static prefix and a non-empty static suffix around one dynamic part.
        // Expand it into a selector over the matching files, each a static dynamic
        // import (and therefore its own lazy chunk), so the dynamic choice resolves
        // at build time to a known set.
        if (TryExpandContext(node.Source, dynamic: true) is { } expanded)
        {
            return expanded;
        }

        return base.VisitImportExpression(node);
    }

    // `{ with: { type: "json" } }`
    private static List<ImportAttribute>? GetAttributes(Expression? options)
    {
        if (GetProperty(options, "with") is not ObjectExpression attributes)
        {
            return null;
        }

        var result = new List<ImportAttribute>();

        foreach (var property in attributes.Properties)
        {
            if (property is Property { Computed: false, Value: StringLiteral value } attribute && GetKey(attribute) is { } name)
            {
                result.Add(new ImportAttribute(name, value.Value));
            }
        }

        return result;
    }

    private static AstNode? GetProperty(AstNode? value, string name)
    {
        while (value is ParenthesizedExpression group)
        {
            value = group.Expression;
        }

        return (value as ObjectExpression)?.Properties.OfType<Property>().LastOrDefault(m => !m.Computed && GetKey(m) == name)?.Value;
    }

    private static string? GetKey(Property property) => property.Key switch
    {
        Identifier id => id.Name,
        StringLiteral text => text.Value,
        _ => null,
    };

    // -- files that are referred to by their location -----------------------

    protected override AstNode VisitNewExpression(NewExpression node)
    {
        if (_scripts.Contains(node))
        {
            return node;
        }

        if (GetUrl(node) is { } url)
        {
            _elements.Add(node);
            _tasks.Add(_report(null, _current, url, new() { Kind = ReferenceKind.Url }));
            return node;
        }

        if (GetCalleeName(node.Callee) is "Worker" or "SharedWorker")
        {
            VisitScript(node.Arguments, isModule: IsModuleType(node.Arguments.ElementAtOrDefault(1)));
        }

        return base.VisitNewExpression(node);
    }

    /// <summary>
    /// Finds the script in <c>new Worker(new URL("./worker.js", import.meta.url))</c> (or
    /// something alike), which in contrast to other files has to be a bundle that works on
    /// its own.
    /// </summary>
    private void VisitScript(IList<Expression> arguments, bool isModule)
    {
        if (arguments.Count > 0 && GetScript(arguments[0]) is { } script && _scripts.Add(script))
        {
            _elements.Add(script);
            _tasks.Add(_report(null, _current, GetUrl(script)!, new() { Kind = isModule ? ReferenceKind.ModuleScript : ReferenceKind.Script }));
        }
    }

    // Also `new URL(…).href` and `new URL(…).toString()`, as some functions only take a text.
    private static NewExpression? GetScript(AstNode argument) => StackGuard.IsLow ? StackGuard.Continue(GetScript, argument) : argument switch
    {
        NewExpression url when GetUrl(url) is not null => url,
        ParenthesizedExpression group => GetScript(group.Expression),
        MemberExpression { Computed: false, Property: Identifier { Name: "href" } } member => GetScript(member.Object),
        CallExpression { Arguments.Count: 0, Callee: MemberExpression { Computed: false, Property: Identifier { Name: "toString" } } method } => GetScript(method.Object),
        _ => null,
    };

    private static bool IsModuleType(AstNode? options) => GetProperty(options, "type") is StringLiteral { Value: "module" };

    private static string? GetUrl(NewExpression node)
        => node is { Callee: Identifier { Name: "URL" }, Arguments: [{ } name, MemberExpression { Computed: false, Property: Identifier { Name: "url" }, Object: MetaProperty { Meta: "import", Property: "meta" } }] }
            ? StaticString(name)
            : null;

    private static string? GetCalleeName(AstNode callee) => callee switch
    {
        Identifier id => id.Name,
        MemberExpression { Computed: false, Property: Identifier id } => id.Name,
        _ => null,
    };

    /// <summary>
    /// If <paramref name="source"/> is a context template (a relative static prefix
    /// and a non-empty static suffix around one dynamic part) that matches files on
    /// disk, returns the expanded selector; otherwise null. <paramref name="dynamic"/>
    /// chooses lazy <c>import()</c> chunks vs. inlined synchronous <c>require()</c>.
    /// </summary>
    private AstNode? TryExpandContext(Expression source, bool dynamic)
    {
        if (_glob is null || source is not TemplateLiteral { Expressions.Count: 1, Quasis.Count: 2 } template)
        {
            return null;
        }

        var prefix = template.Quasis[0].Cooked;
        var suffix = template.Quasis[1].Cooked;
        if (!prefix.StartsWith('.') || suffix.Length == 0)
        {
            return null;
        }

        var matches = _glob(_current, prefix, suffix);
        return matches.Count > 0 ? BuildContextSelector(template.Expressions[0], matches, dynamic) : null;
    }

    /// <summary>
    /// Builds <c>({ "key": () =&gt; import("./dir/key.ext"), … })[keyExpr]()</c> (or
    /// <c>require(…)</c> when <paramref name="dynamic"/> is false) for a context
    /// import/require, registering each inner static import/require so it is resolved
    /// and — for <c>import()</c> — code-split like any other dynamic import. The
    /// dynamic key selects the entry at runtime.
    /// </summary>
    private AstNode BuildContextSelector(Expression keyExpr, IReadOnlyList<(string Key, string Specifier)> matches, bool dynamic)
    {
        var properties = new List<AstNode>();

        foreach (var (key, specifier) in matches)
        {
            Expression inner;

            if (dynamic)
            {
                // Lazy chunk: reported with no host bundle so it is code-split.
                inner = new ImportExpression(new StringLiteral(specifier, specifier));
                _elements.Add(inner);
                _tasks.Add(_report(null, _current, specifier, default));
            }
            else
            {
                // Synchronous require: inlined into this bundle like any other require.
                inner = new CallExpression(
                    new Identifier("require"),
                    new List<Expression> { new StringLiteral(specifier, specifier) },
                    optional: false);
                _elements.Add(inner);
                _tasks.Add(_reportRequire(_bundle, _current, specifier, default));
            }

            var loader = new ArrowFunctionExpression(new List<Parameter>(), inner, false);
            properties.Add(new Property(new StringLiteral(key, key), loader, PropertyKind.Init, false, false, false));
        }

        var map = new ParenthesizedExpression(new ObjectExpression(properties));
        var selected = new MemberExpression(map, keyExpr, computed: true, optional: false);
        return new CallExpression(selected, new List<Expression>(), optional: false);
    }

    protected override AstNode VisitCallExpression(CallExpression node)
    {
        if (_ownRequires == 0 && node.Callee is Identifier ident && ident.Name == "require" && node.Arguments.Count == 1)
        {
            if (StaticString(node.Arguments[0]) is { } specifier)
            {
                _elements.Add(node);
                _tasks.Add(_reportRequire(_bundle, _current, specifier, new() { IsOptional = _attempts > 0 }));
            }
            else if (TryExpandContext(node.Arguments[0], dynamic: false) is { } expanded)
            {
                // A context require — `require(`./dir/${x}.ext`)` — expanded into a
                // selector over synchronous requires of the matching files.
                return expanded;
            }
            else
            {
                // A require() whose argument isn't a constant specifier — left as a
                // real runtime require. The entry bundle's runtime adds a native
                // fallback so it still works on Node/Deno.
                _hasDynamicRequire = true;

                if (_attempts == 0)
                {
                    _computedRequires.Add(node);
                }
            }

            RewriteList(node.Arguments);
            return node;
        }

        // `import("./a").catch(…)`
        if (node.Callee is MemberExpression { Computed: false, Property: Identifier { Name: "catch" }, Object: ImportExpression import })
        {
            _caught = import;
        }

        switch (GetCalleeName(node.Callee))
        {
            // `navigator.serviceWorker.register(…)`
            case "register" when node.Callee is MemberExpression { Object: var container } && GetCalleeName(container) == "serviceWorker":
                VisitScript(node.Arguments, isModule: IsModuleType(node.Arguments.ElementAtOrDefault(1)));
                break;
            // A worklet always consists of modules: `context.audioWorklet.addModule(…)`
            case "addModule":
                VisitScript(node.Arguments, isModule: true);
                break;
        }

        return base.VisitCallExpression(node);
    }

    protected override AstNode Dispatch(AstNode node)
    {
        // Neither a call nor `typeof`: someone else is going to call it.
        _hasDynamicRequire |= node is Identifier { Name: "require" } && _ownRequires == 0;
        return base.Dispatch(node);
    }

    protected override AstNode VisitUnaryExpression(UnaryExpression node)
    {
        if (node is not { Operator: TokenKind.TypeOfKeyword, Argument: Identifier variable })
        {
            return base.VisitUnaryExpression(node);
        }

        _checksRequire |= variable.Name == "require";
        return node;
    }

    protected override AstNode VisitProperty(Property node)
    {
        if (node.Computed || node.Shorthand)
        {
            return base.VisitProperty(node);
        }

        node.Value = NdOpt(node.Value);
        return node;
    }

    protected override AstNode VisitMethodDefinition(MethodDefinition node)
    {
        if (node.Computed)
        {
            return base.VisitMethodDefinition(node);
        }

        RewriteList(node.Decorators);
        node.Value = Ch(node.Value);
        return node;
    }

    protected override AstNode VisitPropertyDefinition(PropertyDefinition node)
    {
        if (node.Computed)
        {
            return base.VisitPropertyDefinition(node);
        }

        RewriteList(node.Decorators);
        node.Value = ExOpt(node.Value);
        return node;
    }

    /// <summary>
    /// Evaluates a <c>require()</c> / <c>import()</c> argument to a constant module
    /// specifier when it is statically knowable, so accidental-dynamic forms are
    /// still bundled: a plain string, a parenthesized one, a template literal with
    /// no substitutions (<c>`./a`</c>), and concatenation of any of these
    /// (<c>"./" + "a"</c>). A genuinely dynamic argument (a variable, a call, a
    /// template with substitutions) returns null and is left untouched — a real
    /// runtime <c>require</c>/<c>import</c>.
    /// </summary>
    private static string? StaticString(Expression expression) => StackGuard.IsLow ? StackGuard.Continue(StaticString, expression) : expression switch
    {
        StringLiteral s => s.Value,
        ParenthesizedExpression p => StaticString(p.Expression),
        TemplateLiteral { Expressions.Count: 0, Quasis.Count: 1 } t => t.Quasis[0].Cooked,
        BinaryExpression { Operator: TokenKind.Plus } b
            => StaticString(b.Left) is { } left && StaticString(b.Right) is { } right
                ? left + right
                : null,
        _ => null,
    };
}
