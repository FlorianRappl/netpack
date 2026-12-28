namespace NetPack.Graph;

using NetPack.Graph.Bundles;

/// <summary>
/// Implements deterministic CSS ordering based on JS module evaluation order
/// and detects when CSS import order conflicts across chunk groups.
/// </summary>
public static class CssOrdering
{
    /// <summary>
    /// Detects ordering conflicts among CSS modules imported by multiple chunk
    /// groups in different relative orders. Uses the per-bundle CSS import lists
    /// (already in the order of evaluation).
    /// </summary>
    public static IEnumerable<CssOrderConflict> DetectConflicts(BundlerContext context)
    {
        var conflicts = new List<CssOrderConflict>();

        var positions = context.CssPerBundleOrder.ToDictionary(
            m => m.Key,
            m => m.Value.Select((node, index) => (node, index)).ToDictionary(n => n.node, n => n.index));

        // Check all pairs of CSS nodes that appear in at least two bundles
        var nodes = context.CssImportedByBundles
            .Where(m => m.Value.Count > 1)
            .Select(m => m.Key)
            .OrderBy(m => m.PostOrderIndex)
            .ToList();

        for (var i = 0; i < nodes.Count; i++)
        {
            for (var j = i + 1; j < nodes.Count; j++)
            {
                var (nodeA, nodeB) = (nodes[i], nodes[j]);
                var bundlesA = context.CssImportedByBundles[nodeA];
                var bundlesB = context.CssImportedByBundles[nodeB];
                var isBefore = false;
                var isAfter = false;

                foreach (var bundle in bundlesA)
                {
                    if (bundlesB.Contains(bundle))
                    {
                        var isOrdered = positions[bundle][nodeA] < positions[bundle][nodeB];
                        isBefore |= isOrdered;
                        isAfter |= !isOrdered;
                    }
                }

                if (isBefore && isAfter)
                {
                    conflicts.Add(new CssOrderConflict(
                        nodeA, nodeB,
                        [.. bundlesA.Select(b => b.Name)],
                        [.. bundlesB.Select(b => b.Name)]));
                }
            }
        }

        return conflicts;
    }

    /// <summary>
    /// Returns the ordered list of CSS file names — useful for diagnostic/debug output.
    /// </summary>
    public static IReadOnlyList<string> GetOrderedCssFiles(BundlerContext context)
    {
        return context.CssImportedByBundles.Keys
            .OrderBy(n => context.CssImporterOrder.TryGetValue(n, out var order) ? order : int.MaxValue)
            .Select(n => Path.GetFileName(n.FileName))
            .ToList();
    }
}

public readonly record struct CssOrderConflict(
    Node ModuleA,
    Node ModuleB,
    IReadOnlyList<string> BundleA,
    IReadOnlyList<string> BundleB
);
