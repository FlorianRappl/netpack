namespace NetPack.Graph;

using System.Text.RegularExpressions;
using NetPack.Config;

/// <summary>
/// Chunk grouping strategy that implements webpack/rspack's
/// <c>optimization.splitChunks</c> with <c>cacheGroups</c>. Builds on top of
/// <see cref="Connected"/>'s shared-module identification, then applies
/// cacheGroup rules to re-group matching modules into named chunks. A shared chunk that
/// is not worth it is dissolved, i.e. its modules are then part of several bundles.
/// </summary>
public class SplitChunksStrategy(SplitChunksConfig config) : IChunkGroupingStrategy
{
    private static readonly Dictionary<string, Regex> _regexCache = [];
    private static readonly object _cacheLock = new();

    public IDictionary<Node, HashSet<Node>> GroupChunks(IEnumerable<Node> entryNodes, BundlerContext context)
    {
        var connected = new Connected((i, nodes) => $"common.{i:0000}{nodes.First().Type}");
        var graphs = new Dictionary<Node, HashSet<Node>>(connected.Apply(entryNodes));

        // The entry points that need a module. What currently holds it is up to `graphs`.
        var moduleParents = connected.Parents
            .Where(kv => !kv.Key.IsEmpty && (kv.Key.Type == ".js" || context.JsFragments.ContainsKey(kv.Key)))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        var groups = (config.CacheGroups ?? [])
            .Select(kv => (Key: kv.Key, Cfg: kv.Value))
            .OrderByDescending(g => g.Cfg.Priority ?? 0)
            .ToList();

        var assignedModules = new HashSet<Node>();
        var chunkRoots = new List<Node>();

        foreach (var (key, group) in groups)
        {
            var matching = moduleParents
                .Where(kv => !assignedModules.Contains(kv.Key))
                .Where(kv => kv.Value.Count > 0)
                .Where(kv => MatchesTest(kv.Key, group.Test))
                .Select(kv => kv.Key)
                .ToHashSet();

            if (matching.Count == 0)
            {
                continue;
            }

            var enforce = group.Enforce == true;
            var minChunks = group.MinChunks ?? config.MinChunks ?? 1;

            if (!enforce)
            {
                var effectiveMinChunks = minChunks;
                var filtered = matching
                    .Where(m => (moduleParents.TryGetValue(m, out var p) ? p.Count : 0) >= effectiveMinChunks)
                    .ToHashSet();

                if (filtered.Count == 0)
                {
                    continue;
                }

                matching = filtered;
            }

            // Skip auto-generated "default" group with no explicit config
            if (key == "default" && group.Test is null && group.Name is null && group.Enforce is null && group.Priority is null)
            {
                continue;
            }

            if (!enforce)
            {
                var totalSize = matching.Sum(m => m.Bytes);
                var minSize = group.MinSize ?? config.MinSize ?? 0;
                if (totalSize < minSize)
                {
                    continue;
                }
            }

            // Groups with the same name end up in the same chunk.
            var chunkName = $"{group.Name ?? key}.js";
            var chunkRoot = chunkRoots.Find(m => m.FileName == chunkName);

            if (chunkRoot is null)
            {
                chunkRoot = new Node(chunkName, matching.Sum(m => m.Bytes));
                chunkRoots.Add(chunkRoot);
                graphs[chunkRoot] = [];
            }

            assignedModules.UnionWith(matching);

            foreach (var modules in graphs.Values)
            {
                if (modules.Overlaps(matching))
                {
                    modules.ExceptWith(matching);
                    modules.Add(chunkRoot);
                }
            }

            graphs[chunkRoot].UnionWith(matching);
        }

        // Apply top-level minSize/minChunks to Connected's auto-extracted shared
        // chunks that remain (the default group wasn't overridden).
        if (config.MinSize > 0 || config.MinChunks > 1)
        {
            var sharedRoots = graphs.Keys
                .Where(k => k.FileName.StartsWith("common."))
                .ToList();

            foreach (var sharedRoot in sharedRoots)
            {
                if (!graphs.TryGetValue(sharedRoot, out var modules))
                {
                    continue;
                }

                var parents = modules.Where(moduleParents.ContainsKey).Select(m => moduleParents[m].Count);

                if ((config.MinChunks > 1 && parents.Any(count => count < config.MinChunks))
                    || (config.MinSize > 0 && modules.Sum(m => m.Bytes) < config.MinSize))
                {
                    // Give the modules back to everyone who uses the chunk.
                    graphs.Remove(sharedRoot);

                    foreach (var owner in graphs.Values)
                    {
                        if (owner.Remove(sharedRoot))
                        {
                            owner.UnionWith(modules);
                        }
                    }
                }
            }
        }

        // Remove empty graphs
        var emptyRoots = graphs
            .Where(kv => kv.Value.Count == 0)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var root in emptyRoots)
        {
            graphs.Remove(root);
        }

        return graphs;
    }

    private static bool MatchesTest(Node module, string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return true;
        }

        if (!_regexCache.TryGetValue(pattern, out var regex))
        {
            lock (_cacheLock)
            {
                if (!_regexCache.TryGetValue(pattern, out regex))
                {
                    regex = new Regex(
                        "^" + Regex.Escape(pattern)
                            .Replace("\\*\\*/", ".*/")
                            .Replace("\\*\\*", ".*")
                            .Replace("\\*", "[^/]*") + "$",
                        RegexOptions.IgnoreCase | RegexOptions.Compiled);
                    _regexCache[pattern] = regex;
                }
            }
        }

        var path = module.FileName.Replace('\\', '/');
        return regex.IsMatch(path);
    }
}
