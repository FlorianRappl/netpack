namespace NetPack.Graph;

/// <summary>
/// Distributes the modules to bundles. Each entry point (and each target of an
/// <c>import()</c>) gets everything it can reach by static imports. Whatever more than one
/// of them can reach is moved to a chunk that they share.
///
/// That includes the entry points themselves. A module that is loaded on demand in one
/// place and imported in another one, or an entry point that is imported by something it
/// loads on demand, still has to exist only once. Its bundle then just refers to the chunk.
/// </summary>
public class Connected(Func<int, IEnumerable<Node>, string> getCommonName)
{
    private readonly Dictionary<Node, HashSet<Node>> allGraphs = [];
    private readonly Dictionary<Node, HashSet<Node>> allNodes = [];
    private readonly Func<int, IEnumerable<Node>, string> GetCommonName = getCommonName;

    public IDictionary<Node, HashSet<Node>> AllGraphs => allGraphs;

    /// <summary>The entry points from which each module can be reached.</summary>
    internal IReadOnlyDictionary<Node, HashSet<Node>> Parents => allNodes;

    public IDictionary<Node, HashSet<Node>> Apply(IEnumerable<Node> nodes)
    {
        Identify(nodes);
        Optimize();
        return allGraphs;
    }

    public static IDictionary<Node, HashSet<Node>> FindIndependentGraphs(IEnumerable<Node> nodes)
    {
        var connected = new Connected((i, _) => $"common#{i}");
        return connected.Apply(nodes);
    }

    private void Identify(IEnumerable<Node> nodes)
    {
        var pending = new Queue<Node>(nodes);

        while (pending.TryDequeue(out var root))
        {
            // A worker does not share anything.
            if (!root.IsAsset && !root.IsStandalone && !allGraphs.ContainsKey(root))
            {
                var graph = Traverse(root, pending);
                Assign(root, graph);
                allGraphs[root] = graph;
            }
        }
    }

    private void Assign(Node parent, HashSet<Node> nodes)
    {
        foreach (var node in nodes)
        {
            if (allNodes.TryGetValue(node, out var parents))
            {
                parents.Add(parent);
            }
            else
            {
                allNodes.Add(node, [parent]);
            }
        }
    }

    private void Optimize()
    {
        var shared = new Dictionary<string, (HashSet<Node> Parents, List<Node> Nodes)>();

        foreach (var (node, parents) in allNodes)
        {
            if (parents.Count > 1 && CanBeShared(node, parents))
            {
                var key = GetKey(parents);

                if (!shared.TryGetValue(key, out var chunk))
                {
                    shared[key] = chunk = (parents, []);
                }

                chunk.Nodes.Add(node);
            }
        }

        // The graph is built concurrently, so nothing in it has a reliable order. The names
        // of the chunks must not change from build to build though.
        var chunks = shared
            .OrderBy(m => m.Value.Nodes.Min(node => node.PostOrderIndex))
            .ThenBy(m => m.Key, StringComparer.Ordinal)
            .Select(m => m.Value)
            .ToList();

        for (var i = 0; i < chunks.Count; i++)
        {
            var (parents, nodes) = chunks[i];
            var name = GetCommonName(i + 1, parents.OrderBy(m => m.FileName, StringComparer.Ordinal));
            var sharedNode = new Node(name, 0);

            foreach (var node in nodes)
            {
                sharedNode.Children.Add(node);
            }

            foreach (var parent in parents)
            {
                allGraphs[parent].ExceptWith(nodes);
                allGraphs[parent].Add(sharedNode);
            }

            allGraphs[sharedNode] = [.. nodes];
        }
    }

    private bool CanBeShared(Node node, HashSet<Node> parents)
    {
        if (node.IsEmpty)
        {
            return false; // has no content, e.g. an external
        }

        // Page and stylesheet are always on their own, even if a script refers to them.
        var isCode = node.Type == ".js";

        if (allGraphs.ContainsKey(node))
        {
            return isCode && parents.All(m => m.Type == ".js");
        }

        // What JSON yields is a module (unless it is just a file that a page refers to).
        return !node.IsAsset || (node.Type == ".json" && parents.All(m => m.Type == ".js"));
    }

    private static string GetKey(HashSet<Node> nodes) => string.Join("|", nodes.Select(m => m.FileName).Order(StringComparer.Ordinal));

    private static HashSet<Node> Traverse(Node root, Queue<Node> references)
    {
        var graph = new HashSet<Node>();
        var pending = new Stack<Node>();
        pending.Push(root);

        while (pending.TryPop(out var current))
        {
            if (graph.Add(current))
            {
                foreach (var node in current.Children)
                {
                    pending.Push(node);
                }

                foreach (var node in current.References)
                {
                    references.Enqueue(node);
                }
            }
        }

        return graph;
    }
}
