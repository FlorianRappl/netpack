namespace NetPack.Fragments;

using NetPack.Syntax.Ast;
using GraphNode = NetPack.Graph.Node;

/// <summary>
/// The parsed representation of a JavaScript/TypeScript module: its NetPack AST,
/// the collected export names, and the map from reference-bearing AST nodes
/// (imports, requires, dynamic imports) to the graph nodes they resolve to.
/// </summary>
public class JsFragment(GraphNode root, SourceFile ast, IDictionary<Node, GraphNode> replacements, string[] exportNames)
{
    public GraphNode Root => root;

    public SourceFile Ast => ast;

    /// <summary>Maps an AST node (import/require/dynamic-import) to the resolved graph node.</summary>
    public IDictionary<Node, GraphNode> Replacements => replacements;

    public string[] ExportNames => exportNames;

    /// <summary>
    /// The JSX factory used to lower this module's JSX elements (the replacement
    /// for <c>React.createElement</c>). Resolved per file from a leading
    /// <c>@jsx</c> pragma or the project's <c>tsconfig.json</c>; defaults to
    /// <c>React.createElement</c>.
    /// </summary>
    public string JsxFactory { get; set; } = "React.createElement";

    /// <summary>
    /// The JSX fragment factory used for <c>&lt;&gt;...&lt;/&gt;</c> shorthand
    /// (the replacement for <c>React.Fragment</c>). Resolved from a leading
    /// <c>@jsxFrag</c> pragma or <c>tsconfig.json</c>; defaults to
    /// <c>React.Fragment</c>.
    /// </summary>
    public string JsxFragmentFactory { get; set; } = "React.Fragment";

    /// <summary>
    /// Content hash of the module source (after define/env substitution).
    /// </summary>
    public string? ContentHash { get; set; }

    /// <summary>
    /// True when a framework already compiled the JSX of the module, i.e. its components are
    /// not those of React.
    /// </summary>
    public bool IsOpaque { get; set; }

    /// <summary>
    /// True when the module contains a <c>require(&lt;expr&gt;)</c> that is left in place,
    /// as its argument is not a constant specifier or refers to something that was not
    /// found. The entry bundle uses this to decide whether its runtime needs a
    /// native-require fallback (Node/Deno only).
    /// </summary>
    public bool HasDynamicRequire { get; set; }

    /// <summary>
    /// True for a JSON file, whose content is the value of the module: it is what a
    /// <c>require</c> or a default import yields, and its keys can be imported by name.
    /// </summary>
    public bool IsJson { get; init; }

    /// <summary>True when the module waits for a promise outside of any function.</summary>
    public bool HasTopLevelAwait { get; init; }

    /// <summary>
    /// True when the module reads or writes <c>exports</c> / <c>module.exports</c>, so what
    /// it exports is not (only) what its <c>export</c> statements say.
    /// </summary>
    public bool UsesExportsObject { get; init; }

    /// <summary>
    /// The names an ES module assigns to after their declaration, wherever that happens.
    /// An import has to follow such a binding instead of copying its value once.
    /// </summary>
    public IReadOnlySet<string> AssignedNames { get; init; } = NoNames;

    /// <summary>
    /// The calls of <c>require</c> whose argument is only known at runtime, unless the module
    /// is prepared for an environment without <c>require</c>.
    /// </summary>
    internal IReadOnlyList<CallExpression> ComputedRequires { get; init; } = [];

    private static readonly HashSet<string> NoNames = [];

    /// <summary>
    /// Makes a copy whose tree can be changed independently, for a module that ends up in
    /// more than one bundle.
    /// </summary>
    internal JsFragment Copy()
    {
        var references = new Dictionary<Node, GraphNode>(replacements.Count);
        var tree = AstCloner.Clone(ast, (node, copy) =>
        {
            if (replacements.TryGetValue(node, out var target))
            {
                references[copy] = target;
            }
        });

        return new JsFragment(root, tree, references, exportNames)
        {
            JsxFactory = JsxFactory,
            JsxFragmentFactory = JsxFragmentFactory,
            ContentHash = ContentHash,
            IsOpaque = IsOpaque,
            HasDynamicRequire = HasDynamicRequire,
            IsJson = IsJson,
            HasTopLevelAwait = HasTopLevelAwait,
            UsesExportsObject = UsesExportsObject,
            AssignedNames = AssignedNames,
        };
    }
}
