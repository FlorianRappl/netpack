namespace NetPack.Graph.Bundles;

using NetPack.Syntax;
using System.Collections.Generic;
using System.Linq;
using NetPack.Fragments;
using NetPack.Graph.Visitors;
using Ast = NetPack.Syntax.Ast;

/// <summary>
/// Where an exported name of a module gets its value from.
/// </summary>
/// <param name="Local">The variable of the module that is exported, unless the name is
/// passed on from another module.</param>
/// <param name="Source">The module the name is passed on from.</param>
/// <param name="Imported">The name within <paramref name="Source"/>; null for the module
/// as a whole (<c>export * as ns from "…"</c>).</param>
internal sealed record ExportBinding(string? Local, Node? Source, string? Imported);

/// <summary>What the link step knows about a single module.</summary>
internal sealed class ModuleLink(Node node, JsFragment fragment)
{
    public Node Node => node;

    public JsFragment Fragment => fragment;

    /// <summary>True when the file uses <c>import</c> or <c>export</c>. Everything else is
    /// treated as CommonJS, i.e. exports whatever ends up in <c>module.exports</c>.</summary>
    public bool IsEsModule { get; set; }

    /// <summary>True when the <c>export</c> statements tell everything that is exported.</summary>
    public bool HasKnownExports => IsEsModule && !fragment.UsesExportsObject && !fragment.IsJson;

    /// <summary>True when the module (indirectly) requires itself, so that it can be seen
    /// by others while it is still running.</summary>
    public bool IsCyclic { get; set; }

    /// <summary>Identifies the cycle; modules with the same number require each other.</summary>
    public int Cycle { get; set; } = -1;

    // Position in the search for cycles, and the lowest one that can be reached from here.
    internal int Index { get; set; } = -1;

    internal int Lowest { get; set; }

    /// <summary>True when the module, or one that it imports, awaits something before it
    /// is ready.</summary>
    public bool IsAsync { get; set; }

    /// <summary>The names this module exports explicitly.</summary>
    public Dictionary<string, ExportBinding> Exports { get; } = new(System.StringComparer.Ordinal);

    /// <summary>The modules named in <c>export * from "…"</c>.</summary>
    public List<Node> Stars { get; } = [];

    /// <summary>The top-level names bound by imports.</summary>
    public Dictionary<string, ExportBinding> Imports { get; } = new(System.StringComparer.Ordinal);

    /// <summary>The top-level names declared by a single statement of the module body.</summary>
    public HashSet<string> Declared { get; } = new(System.StringComparer.Ordinal);

    /// <summary>The top-level names declared more than once, e.g. by several <c>var</c>.</summary>
    public HashSet<string> Redeclared { get; } = new(System.StringComparer.Ordinal);

    /// <summary>What <c>export * from "…"</c> takes from modules that are not part of
    /// the build.</summary>
    public bool HasUnknownStars { get; set; }

    /// <summary>True when CommonJS code gets hold of this ES module, so that it has to be
    /// recognizable as one.</summary>
    public bool IsMarked { get; set; }

    /// <summary>The runtime helpers the lowered module calls.</summary>
    public RuntimeHelpers Helpers { get; set; }

    /// <summary>
    /// True when copying the value of a variable once, right after its declaration, is
    /// not enough. That is the case if it is assigned to later on or if it is declared
    /// somewhere within a block (<c>if (x) { var y = 1; } export { y };</c>).
    /// </summary>
    public bool Changes(string local) => fragment.AssignedNames.Contains(local) || !Declared.Contains(local);
}

/// <summary>
/// Knows how the modules of a build refer to each other. ES modules import variables, not
/// values: an import sees every later change, and two modules that import each other work
/// as long as they do not use what is not there yet. Following a binding costs a bit of
/// size and speed though, while copying it once is the same thing for nearly every module.
/// This analysis tells the few cases apart in which it is not.
///
/// It reflects the modules after tree shaking and is shared by all bundles of a build.
/// </summary>
internal sealed class ModuleLinks
{
    private readonly Dictionary<Node, ModuleLink> _links;

    private ModuleLinks(Dictionary<Node, ModuleLink> links) => _links = links;

    public ModuleLink? Get(Node node) => _links.GetValueOrDefault(node);

    /// <summary>
    /// The modules that are part of more than one bundle, which happens if the chunk they
    /// would share is considered too small (see <see cref="SplitChunksStrategy"/>).
    /// </summary>
    public required IReadOnlySet<Node> Duplicates { get; init; }

    /// <summary>Those among them that are found more than once on a page, i.e. not only in
    /// a worker.</summary>
    public required IReadOnlySet<Node> Shared { get; init; }

    public static ModuleLinks Compute(BundlerContext context)
    {
        var links = new Dictionary<Node, ModuleLink>(context.JsFragments.Count);

        foreach (var (node, fragment) in context.JsFragments)
        {
            links[node] = new ModuleLink(node, fragment);
        }

        System.Threading.Tasks.Parallel.ForEach(links.Values, Describe);
        MarkCycles(links);
        MarkAsync(links);
        MarkRequired(links);
        var duplicates = FindDuplicates(context.Bundles.Values, context);
        var result = new ModuleLinks(links)
        {
            Duplicates = duplicates,
            Shared = duplicates.Count == 0 ? duplicates : FindDuplicates(context.Bundles.Values.Where(m => !m.IsStandalone), context),
        };

        System.Threading.Tasks.Parallel.ForEach(links.Values, link => link.Helpers = result.FindHelpers(link));
        return result;
    }

    /// <summary>
    /// Tells whether <paramref name="importer"/> has to follow the export
    /// <paramref name="name"/> of <paramref name="target"/> instead of reading it once.
    /// </summary>
    public bool IsLive(ModuleLink importer, Node target, string name)
        => InSameCycle(importer, target) || Changes(target, name, null);

    /// <summary>Tells whether the value of an export of <paramref name="link"/> can change
    /// after it was assigned.</summary>
    public bool IsLive(ModuleLink link, ExportBinding binding)
        => binding switch
        {
            { Local: { } local } => link.Changes(local),
            { Source: { } source, Imported: { } name } => IsLive(link, source, name),
            _ => false,
        };

    /// <summary>
    /// Tells how <c>export * from "…"</c> can be done: true if the exports of
    /// <paramref name="star"/> may just be copied, false if they have to be followed, and
    /// null if they have to be looked at one by one (all but <c>default</c> count).
    /// </summary>
    public bool? CopiesStar(ModuleLink link, Node star)
    {
        if (InSameCycle(link, star) || HasLiveExports(star))
        {
            return false;
        }

        return Get(star) is { HasKnownExports: true } target && !target.Exports.ContainsKey("default") ? true : null;
    }

    public bool InSameCycle(ModuleLink importer, Node target)
        => importer.IsCyclic && Get(target)?.Cycle == importer.Cycle;

    /// <summary>Tells whether any export of the module can change once it has run.</summary>
    public bool HasLiveExports(Node node) => HasLiveExports(node, []);

    private bool HasLiveExports(Node node, HashSet<Node> seen)
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(static m => m.self.HasLiveExports(m.node, m.seen), (self: this, node, seen));
        }

        if (!seen.Add(node) || Get(node) is not { IsEsModule: true } link)
        {
            return false;
        }

        foreach (var name in link.Exports.Keys)
        {
            if (Changes(node, name, null))
            {
                return true;
            }
        }

        foreach (var star in link.Stars)
        {
            if (HasLiveExports(star, seen))
            {
                return true;
            }
        }

        return false;
    }

    private bool Changes(Node node, string name, HashSet<(Node, string)>? seen)
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(static m => m.self.Changes(m.node, m.name, m.seen), (self: this, node, name, seen));
        }

        if (Get(node) is not { IsEsModule: true } link)
        {
            return false;
        }

        if (link.Exports.TryGetValue(name, out var binding))
        {
            if (binding.Source is null)
            {
                return binding.Local is not null && link.Changes(binding.Local);
            }

            return binding.Imported is not null && Follow(binding.Source, binding.Imported, ref seen);
        }

        foreach (var star in link.Stars)
        {
            if (name != "default" && Follow(star, name, ref seen))
            {
                return true;
            }
        }

        return false;

        bool Follow(Node source, string imported, ref HashSet<(Node, string)>? seen)
            => (seen ??= [(node, name)]).Add((source, imported)) && Changes(source, imported, seen);
    }

    /// <summary>
    /// Lists every name a module exports, including those that come from
    /// <c>export *</c>. <paramref name="complete"/> is false if some of them are only
    /// known at runtime, as they originate from a CommonJS module.
    /// </summary>
    public List<string> GetExportNames(Node node, out bool complete)
    {
        var names = new List<string>();
        var known = new HashSet<string>(System.StringComparer.Ordinal);
        complete = AddExportNames(node, isRoot: true, names, known, []);
        return names;
    }

    private bool AddExportNames(Node node, bool isRoot, List<string> names, HashSet<string> known, HashSet<Node> seen)
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(static m => m.self.AddExportNames(m.node, m.isRoot, m.names, m.known, m.seen), (self: this, node, isRoot, names, known, seen));
        }

        if (!seen.Add(node))
        {
            return true;
        }

        if (Get(node) is not { HasKnownExports: true } link)
        {
            return false;
        }

        foreach (var name in link.Exports.Keys)
        {
            // `export *` passes on everything but the default export.
            if ((isRoot || name != "default") && known.Add(name))
            {
                names.Add(name);
            }
        }

        var complete = !link.HasUnknownStars;

        foreach (var star in link.Stars)
        {
            complete &= AddExportNames(star, isRoot: false, names, known, seen);
        }

        return complete;
    }

    // -- single module -------------------------------------------------------

    private static void Describe(ModuleLink link)
    {
        var fragment = link.Fragment;

        if (fragment is JsExternalFragment)
        {
            return; // stands for whatever the environment provides
        }

        var names = new List<string>();

        foreach (var statement in fragment.Ast.Body)
        {
            link.IsEsModule |= JsVisitor.IsModuleSyntax(statement);

            switch (statement)
            {
                case Ast.ImportDeclaration import when fragment.Replacements.TryGetValue(import, out var source):
                    foreach (var specifier in import.Specifiers)
                    {
                        link.Imports[specifier.Local.Name] = new ExportBinding(null, source, specifier switch
                        {
                            Ast.ImportDefaultSpecifier => "default",
                            Ast.ImportSpecifier named => NameOf(named.Imported),
                            _ => null,
                        });
                    }
                    break;
                case Ast.ImportDeclaration import: // provided by the environment
                    foreach (var specifier in import.Specifiers)
                    {
                        Declare(specifier.Local.Name);
                    }
                    break;
                case Ast.ExportNamedDeclaration { Declaration: { } declaration }:
                    DeclareAll(declaration);
                    break;
                case Ast.ExportDefaultDeclaration { Declaration: Ast.Statement declaration }:
                    DeclareAll(declaration);
                    break;
                default:
                    DeclareAll(statement);
                    break;
            }
        }

        link.Declared.ExceptWith(link.Redeclared);

        if (!link.IsEsModule)
        {
            link.IsEsModule = fragment.HasTopLevelAwait;
            return;
        }

        foreach (var statement in fragment.Ast.Body)
        {
            switch (statement)
            {
                case Ast.ExportNamedDeclaration { Declaration: { } declaration }:
                    foreach (var name in DeclaredNames(declaration, names))
                    {
                        link.Exports[name] = new ExportBinding(name, null, null);
                    }
                    break;
                case Ast.ExportNamedDeclaration { TypeOnly: false } list:
                    var from = default(Node);

                    var isProvided = list.Source is not null && !fragment.Replacements.TryGetValue(list, out from);

                    foreach (var specifier in list.Specifiers)
                    {
                        if (!specifier.TypeOnly)
                        {
                            var local = NameOf(specifier.Local);
                            link.Exports[NameOf(specifier.Exported)] = isProvided
                                ? new ExportBinding(null, null, null)
                                : from is not null
                                ? new ExportBinding(null, from, local)
                                : link.Imports.GetValueOrDefault(local) ?? new ExportBinding(local, null, null);
                        }
                    }
                    break;
                case Ast.ExportDefaultDeclaration export:
                    var id = export.Declaration switch
                    {
                        Ast.FunctionDeclaration function => function.Id?.Name,
                        Ast.ClassDeclaration cls => cls.Id?.Name,
                        _ => null,
                    };
                    link.Exports["default"] = new ExportBinding(id, null, null);
                    break;
                case Ast.ExportAllDeclaration all when fragment.Replacements.TryGetValue(all, out var source):
                    if (all.Exported is { } ns)
                    {
                        link.Exports[ns.Name] = new ExportBinding(null, source, null);
                    }
                    else
                    {
                        link.Stars.Add(source);
                    }
                    break;
                case Ast.ExportAllDeclaration { Exported: { } provided }:
                    link.Exports[provided.Name] = new ExportBinding(null, null, null);
                    break;
                case Ast.ExportAllDeclaration:
                    link.HasUnknownStars = true;
                    break;
            }
        }

        void DeclareAll(Ast.Statement declaration)
        {
            foreach (var name in DeclaredNames(declaration, names))
            {
                Declare(name);
            }
        }

        void Declare(string name)
        {
            if (!link.Declared.Add(name))
            {
                link.Redeclared.Add(name);
            }
        }
    }

    internal static List<string> DeclaredNames(Ast.Statement declaration, List<string> names)
    {
        names.Clear();

        switch (declaration)
        {
            case Ast.VariableStatement variable:
                foreach (var declarator in variable.Declarations)
                {
                    Ast.BindingNames.Collect(declarator.Id, names);
                }
                break;
            case Ast.FunctionDeclaration { Id: { } id }:
                names.Add(id.Name);
                break;
            case Ast.ClassDeclaration { Id: { } id }:
                names.Add(id.Name);
                break;
        }

        return names;
    }

    public static string NameOf(Ast.Node node) => node switch
    {
        Ast.Identifier id => id.Name,
        Ast.StringLiteral literal => literal.Value,
        _ => string.Empty,
    };

    /// <summary>
    /// Finds out which runtime helpers a module needs. The bundle that carries the runtime
    /// has to know that also for the modules within the chunks it loads.
    /// </summary>
    private RuntimeHelpers FindHelpers(ModuleLink link)
    {
        var fragment = link.Fragment;

        if (fragment is JsExternalFragment)
        {
            return RuntimeHelpers.External;
        }

        var helpers = link.IsMarked ? RuntimeHelpers.Mark : RuntimeHelpers.None;

        if (fragment.HasDynamicRequire)
        {
            helpers |= RuntimeHelpers.Missing;
        }

        foreach (var (reference, target) in fragment.Replacements)
        {
            if (Get(target) is not { } other)
            {
                continue;
            }

            if (reference is Ast.Statement && link.IsAsync && other.IsAsync)
            {
                helpers |= RuntimeHelpers.Async;
            }

            if (other.HasKnownExports)
            {
                continue;
            }

            switch (reference)
            {
                case Ast.ImportExpression:
                    helpers |= RuntimeHelpers.Namespace;
                    break;
                case Ast.ImportDeclaration import when !other.Fragment.IsJson:
                    foreach (var specifier in import.Specifiers)
                    {
                        helpers |= specifier switch
                        {
                            Ast.ImportNamespaceSpecifier => RuntimeHelpers.Namespace,
                            Ast.ImportDefaultSpecifier or Ast.ImportSpecifier { Imported: Ast.Identifier { Name: "default" } or Ast.StringLiteral { Value: "default" } } => RuntimeHelpers.Default,
                            _ => RuntimeHelpers.None,
                        };
                    }
                    break;
                case Ast.ExportNamedDeclaration list when !other.Fragment.IsJson && list.Specifiers.Any(m => NameOf(m.Local) == "default"):
                    helpers |= RuntimeHelpers.Default;
                    break;
                case Ast.ExportAllDeclaration { Exported: not null } when !other.Fragment.IsJson:
                    helpers |= RuntimeHelpers.Namespace;
                    break;
            }
        }

        if (!link.IsEsModule)
        {
            return helpers;
        }

        foreach (var statement in fragment.Ast.Body)
        {
            // Neither found nor external, which in some formats is taken for CommonJS.
            if (statement is Ast.ImportDeclaration { Specifiers.Count: > 0 } or Ast.ExportNamedDeclaration { Source: not null } or Ast.ExportAllDeclaration
                && !fragment.Replacements.ContainsKey(statement))
            {
                helpers |= RuntimeHelpers.Default | RuntimeHelpers.Namespace;
            }
        }

        var stars = link.Stars.ConvertAll(star => CopiesStar(link, star));

        if (link.HasUnknownStars || stars.Contains(null) || stars.Contains(false))
        {
            helpers |= RuntimeHelpers.Star;
        }

        if (link.IsCyclic || stars.Contains(false) || link.Exports.Values.Any(binding => IsLive(link, binding)))
        {
            helpers |= RuntimeHelpers.Define;
        }

        return helpers;
    }

    // -- whole graph -----------------------------------------------------------

    /// <summary>Finds the cycles (the strongly connected components, by Tarjan) without
    /// recursion, as import chains can be very long.</summary>
    private static void MarkCycles(Dictionary<Node, ModuleLink> links)
    {
        var component = new Stack<ModuleLink>();
        var path = new Stack<(ModuleLink Link, IEnumerator<Node> Targets)>();
        var count = 0;
        var cycles = 0;

        foreach (var root in links.Values)
        {
            if (root.Index >= 0)
            {
                continue;
            }

            Enter(root);

            while (path.Count > 0)
            {
                var (link, targets) = path.Peek();

                if (targets.MoveNext())
                {
                    if (targets.Current == link.Node)
                    {
                        link.IsCyclic = true;
                    }
                    else if (links.TryGetValue(targets.Current, out var target))
                    {
                        if (target.Index < 0)
                        {
                            Enter(target);
                        }
                        else if (target.Cycle < 0) // still open
                        {
                            link.Lowest = System.Math.Min(link.Lowest, target.Index);
                        }
                    }

                    continue;
                }

                path.Pop();

                if (path.TryPeek(out var parent))
                {
                    parent.Link.Lowest = System.Math.Min(parent.Link.Lowest, link.Lowest);
                }

                if (link.Lowest == link.Index)
                {
                    var isCycle = component.Peek() != link;
                    ModuleLink member;

                    do
                    {
                        member = component.Pop();
                        member.Cycle = cycles;
                        member.IsCyclic |= isCycle;
                    }
                    while (member != link);

                    cycles++;
                }
            }
        }

        void Enter(ModuleLink link)
        {
            link.Index = link.Lowest = count++;
            component.Push(link);
            path.Push((link, StaticTargets(link).GetEnumerator()));
        }
    }

    /// <summary>A module that awaits something delays everyone who imports it.</summary>
    private static void MarkAsync(Dictionary<Node, ModuleLink> links)
    {
        var queue = new Queue<ModuleLink>();

        foreach (var link in links.Values)
        {
            if (link.Fragment.HasTopLevelAwait)
            {
                link.IsAsync = true;
                queue.Enqueue(link);
            }
        }

        if (queue.Count == 0)
        {
            return;
        }

        var importers = new Dictionary<Node, List<ModuleLink>>();

        foreach (var link in links.Values)
        {
            foreach (var (reference, target) in link.Fragment.Replacements)
            {
                if (reference is Ast.Statement)
                {
                    if (!importers.TryGetValue(target, out var list))
                    {
                        importers[target] = list = [];
                    }

                    list.Add(link);
                }
            }
        }

        while (queue.TryDequeue(out var link))
        {
            foreach (var importer in importers.GetValueOrDefault(link.Node) ?? [])
            {
                if (!importer.IsAsync)
                {
                    importer.IsAsync = true;
                    queue.Enqueue(importer);
                }
            }
        }
    }

    private static void MarkRequired(Dictionary<Node, ModuleLink> links)
    {
        foreach (var link in links.Values)
        {
            // Goes with `module.exports` as well, but still has an `export default`.
            link.IsMarked |= link.IsEsModule && !link.HasKnownExports && link.Exports.Count > 0;

            foreach (var (reference, target) in link.Fragment.Replacements)
            {
                if (reference is Ast.CallExpression && links.TryGetValue(target, out var required) && required.IsEsModule)
                {
                    required.IsMarked = true;
                }
            }
        }
    }

    private static HashSet<Node> FindDuplicates(IEnumerable<Bundle> bundles, BundlerContext context)
    {
        var seen = new HashSet<Node>();
        var duplicates = new HashSet<Node>();

        foreach (var bundle in bundles)
        {
            if (bundle is JsBundle)
            {
                foreach (var node in bundle.Items)
                {
                    if (context.JsFragments.TryGetValue(node, out var fragment) && fragment is not JsExternalFragment && !seen.Add(node))
                    {
                        duplicates.Add(node);
                    }
                }
            }
        }

        return duplicates;
    }

    // Everything that runs along with the module, i.e. all but `import(…)`.
    private static IEnumerable<Node> StaticTargets(ModuleLink link)
    {
        foreach (var (reference, target) in link.Fragment.Replacements)
        {
            if (reference is not (Ast.ImportExpression or Ast.NewExpression))
            {
                yield return target;
            }
        }
    }
}
