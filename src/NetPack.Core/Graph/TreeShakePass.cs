namespace NetPack.Graph;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetPack.Fragments;
using NetPack.Syntax.Optimizer;
using Ast = NetPack.Syntax.Ast;

/// <summary>
/// The whole-program tree-shaking pass, run once before an optimizing build is
/// written out. It:
/// <list type="number">
/// <item>determines which modules are side-effect-free (a package.json
/// <c>sideEffects:false</c>, or a provably pure module whose dependencies are
/// all side-effect-free);</item>
/// <item>shakes every module — dropping dead declarations, unused exports, and
/// unused imports of side-effect-free modules;</item>
/// <item>recomputes reachability from the bundle roots over the surviving import
/// edges and removes now-unreferenced modules from each bundle.</item>
/// </list>
/// The result: importing one helper from a side-effect-free package no longer
/// pulls the rest of it into the bundle.
/// </summary>
public static class TreeShakePass
{
    public static void Run(BundlerContext context)
    {
        var fragments = context.JsFragments;
        var sideEffectFree = ComputeSideEffectFree(context);

        // 1. Shake every module; collect the import / re-export edges that were
        //    dropped (keyed by the AST node, matching fragment.Replacements keys).
        //    Shaking a module only touches its own AST (everything shared is read-only
        //    by now), so the modules are processed in parallel.
        var removedEdges = new HashSet<Ast.Node>(ReferenceComparer<Ast.Node>.Instance);
        Parallel.ForEach(fragments, entry =>
        {
            var fragment = entry.Value;
            var used = context.GetUsedExports(entry.Key);

            bool TargetPure(Ast.Node statement)
                => fragment.Replacements.TryGetValue(statement, out var target) && IsTargetFree(target, fragments, sideEffectFree);

            var removed = TreeShaker.Shake(fragment.Ast, used, TargetPure, [RootOf(fragment.JsxFactory), RootOf(fragment.JsxFragmentFactory)]);

            if (removed.Count > 0)
            {
                lock (removedEdges)
                {
                    removedEdges.UnionWith(removed);
                }
            }
        });

        // 2. Reachability from every bundle root over surviving edges.
        var live = new HashSet<Node>();
        var queue = new Queue<Node>();
        foreach (var root in context.Bundles.Keys)
        {
            queue.Enqueue(root);
        }

        while (queue.Count > 0)
        {
            var module = queue.Dequeue();
            if (!live.Add(module))
            {
                continue;
            }
            if (fragments.TryGetValue(module, out var fragment))
            {
                foreach (var edge in fragment.Replacements)
                {
                    if (removedEdges.Contains(edge.Key))
                    {
                        continue; // this import / re-export was shaken away
                    }
                    queue.Enqueue(edge.Value);
                }
            }
        }

        // 3. Drop dead modules from each bundle (never touching non-JS items).
        foreach (var bundle in context.Bundles.Values)
        {
            bundle.Items = bundle.Items.Where(node => !fragments.ContainsKey(node) || live.Contains(node)).ToArray();
        }

        // 4. A shared chunk without any modules left does not need to be loaded.
        foreach (var (root, bundle) in context.Bundles)
        {
            if (bundle is NetPack.Graph.Bundles.JsBundle { IsShared: true, Items.Length: 0 } && context.Bundles.TryRemove(root, out _))
            {
                foreach (var other in context.Bundles.Values)
                {
                    other.Items = other.Items.Where(node => node != root).ToArray();
                }
            }
        }

        context.ResetLinks();
    }

    // `React.createElement` → `React`
    private static string RootOf(string factory)
        => factory.IndexOf('.') is var dot and > 0 ? factory[..dot] : factory;

    private static bool IsTargetFree(Node target, IReadOnlyDictionary<Node, JsFragment> fragments, HashSet<Node> sideEffectFree)
        // Non-JS targets (assets referenced by URL) run no code, so they are pure.
        => !fragments.ContainsKey(target) || sideEffectFree.Contains(target);

    private static HashSet<Node> ComputeSideEffectFree(BundlerContext context)
    {
        var fragments = context.JsFragments;
        var free = new HashSet<Node>();
        var heuristicPure = new Dictionary<Node, bool>();
        var remainingDependencies = new Dictionary<Node, int>();
        var dependents = new Dictionary<Node, List<Node>>();
        var findPackage = CreatePackageLookup(context);
        var modules = fragments.ToArray();
        var isPure = new bool[modules.Length];

        // The one thing here that has to look at the code.
        Parallel.For(0, modules.Length, i => isPure[i] = modules[i].Value.IsJson || !TreeShaker.HasTopLevelSideEffects(modules[i].Value.Ast));

        for (var i = 0; i < modules.Length; i++)
        {
            var entry = modules[i];
            var node = entry.Key;
            var package = findPackage(node.FileName);
            var packageFree = package is not null && !package.HasSideEffects(node.FileName);
            heuristicPure[node] = isPure[i];

            if (packageFree)
            {
                free.Add(node); // the package guarantees the whole subtree is pure
            }

            var uniqueDependencies = new HashSet<Node>();
            foreach (var target in entry.Value.Replacements.Values)
            {
                if (fragments.ContainsKey(target) && uniqueDependencies.Add(target))
                {
                    if (!dependents.TryGetValue(target, out var list))
                    {
                        list = new List<Node>();
                        dependents[target] = list;
                    }

                    list.Add(node);
                }
            }

            remainingDependencies[node] = uniqueDependencies.Count;
        }

        var queue = new Queue<Node>();

        foreach (var entry in modules)
        {
            var node = entry.Key;
            if (!heuristicPure[node])
            {
                continue;
            }

            if (free.Contains(node) || remainingDependencies[node] == 0)
            {
                if (free.Add(node))
                {
                    queue.Enqueue(node);
                }
            }
        }

        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (!dependents.TryGetValue(node, out var list))
            {
                continue;
            }

            foreach (var dependent in list)
            {
                if (free.Contains(dependent))
                {
                    continue;
                }

                if (remainingDependencies[dependent] > 0)
                {
                    remainingDependencies[dependent]--;
                }

                if (heuristicPure[dependent] && remainingDependencies[dependent] == 0 && free.Add(dependent))
                {
                    queue.Enqueue(dependent);
                }
            }
        }

        return free;
    }

    /// <summary>
    /// Returns a lookup for the innermost package owning a file. The packages are
    /// indexed by directory up front, as walking a file's ancestors is far cheaper
    /// than matching every module against every package.
    /// </summary>
    private static Func<string, Dependency?> CreatePackageLookup(BundlerContext context)
    {
        var packages = new Dictionary<string, Dependency?>(StringComparer.Ordinal);

        foreach (var dependency in context.Dependencies)
        {
            if (Path.GetDirectoryName(dependency.Location) is { } directory)
            {
                packages.TryAdd(directory, dependency);
            }
        }

        return file => Find(Path.GetDirectoryName(file));

        Dependency? Find(string? directory)
        {
            if (string.IsNullOrEmpty(directory))
            {
                return null;
            }

            if (!packages.TryGetValue(directory, out var package))
            {
                package = Find(Path.GetDirectoryName(directory));
                packages[directory] = package;
            }

            return package;
        }
    }

    private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ReferenceComparer<T> Instance = new();
        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
