namespace NetPack.Graph;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Knows the packages that ship the same thing twice without <c>exports</c> to tell which is
/// which: as an ES module (<c>module</c>) and as a CommonJS module (<c>main</c>). Whoever
/// uses <c>require</c> counts on the latter, as <c>module.exports</c> may be a function. If
/// others import the package, everybody has to use that one: two instances of, e.g., a React
/// context would not know each other.
/// </summary>
internal sealed class PackageEntries
{
    private readonly ConcurrentDictionary<string, string> _mains = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(Node User, Node Module)> _users = [];

    /// <summary>Notes that <paramref name="main"/> has been required, for which an import
    /// gets <paramref name="module"/>.</summary>
    public void Add(string module, string main) => _mains.TryAdd(module, main);

    /// <summary>
    /// Notes that a module gets another one by the name of its package. The files of the
    /// package itself refer to each other directly, e.g. <c>main</c> may be nothing but a
    /// wrapper for <c>module</c>.
    /// </summary>
    public void AddUser(Node user, Node module) => _users.Enqueue((user, module));

    /// <summary>Makes sure that there is only one of the two in the graph.</summary>
    public void Unify(BundlerContext context)
    {
        if (_mains.IsEmpty)
        {
            return;
        }

        var referenced = context.Modules.Values.SelectMany(m => m.References).ToHashSet();
        var targets = new Dictionary<Node, Node>();

        foreach (var (module, main) in _mains)
        {
            if (context.Modules.TryGetValue(module, out var from) && context.Modules.TryGetValue(main, out var to)
                // An entry point is what has been asked for.
                && (!context.Bundles.ContainsKey(from) || referenced.Contains(from)))
            {
                targets[from] = to;
            }
        }

        if (targets.Count == 0)
        {
            return;
        }

        var candidates = Follow(targets.Keys);

        var users = _users.Where(m => targets.ContainsKey(m.Module)).ToHashSet();

        foreach (var user in users.Select(m => m.User).Distinct())
        {
            user.Children = Redirect(user, user.Children);
            user.References = Redirect(user, user.References);

            if (context.JsFragments.TryGetValue(user, out var fragment))
            {
                foreach (var (reference, node) in fragment.Replacements.ToList())
                {
                    fragment.Replacements[reference] = GetTarget(user, node);
                }
            }
        }

        // What only the unused file needs is not needed anymore.
        candidates.ExceptWith(Follow(context.Modules.Values.Where(m => !candidates.Contains(m) || IsEntry(m)).ToList()));
        Remove(context, candidates);

        bool IsEntry(Node node) => context.Bundles.TryGetValue(node, out var bundle) && bundle.IsPrimary;

        ConcurrentBag<Node> Redirect(Node user, ConcurrentBag<Node> nodes)
            => [.. nodes.Select(m => GetTarget(user, m)).Distinct()];

        Node GetTarget(Node user, Node node)
            => targets.TryGetValue(node, out var target) && users.Contains((user, node)) ? target : node;
    }

    private static HashSet<Node> Follow(IEnumerable<Node> start)
    {
        var seen = new HashSet<Node>();
        var pending = new Stack<Node>(start);

        while (pending.TryPop(out var node))
        {
            if (seen.Add(node))
            {
                foreach (var next in node.Children.Concat(node.References))
                {
                    pending.Push(next);
                }
            }
        }

        return seen;
    }

    private static void Remove(BundlerContext context, HashSet<Node> nodes)
    {
        foreach (var (key, node) in context.Modules)
        {
            if (nodes.Contains(node))
            {
                context.Modules.TryRemove(key, out _);
            }
        }

        foreach (var node in nodes)
        {
            context.JsFragments.TryRemove(node, out _);
            context.CssFragments.TryRemove(node, out _);
            context.CssImports.TryRemove(node, out _);
            context.CssModuleNodes.TryRemove(node, out _);
            context.CssImportedByBundles.TryRemove(node, out _);
            context.Assets.TryRemove(node, out _);
            context.Bundles.TryRemove(node, out _);
        }
    }
}
