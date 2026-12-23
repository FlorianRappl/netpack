namespace NetPack.Graph;

using NetPack.Fragments;
using NetPack.Graph.Bundles;

/// <summary>
/// Analyzes CSS imports to determine which CSS files are shared across multiple
/// entry points and should be extracted into separate CSS chunks.
/// </summary>
public class CssChunkSplitter
{
    private readonly BundlerContext _context;

    public CssChunkSplitter(BundlerContext context)
    {
        _context = context;
    }

    /// <summary>
    /// Computes shared CSS files that are imported by multiple entry bundles.
    /// Returns a mapping of CSS nodes to the shared chunk names, sorted by the
    /// post-order index of the CSS file so that shared chunks retain deterministic
    /// ordering across builds.
    /// </summary>
    public IDictionary<Node, string> ComputeSharedCss()
    {
        var sharedCss = new Dictionary<Node, string>();

        // A chunk has to be linked by a page. Without one, all styles are set up by the
        // modules that import them.
        if (_context.HtmlFragments.IsEmpty)
        {
            return sharedCss;
        }

        // Find CSS files imported by multiple bundles, in the order of evaluation. Those
        // that a page links on its own are not in need of a chunk.
        var chunkIndex = 1;
        foreach (var (cssNode, bundles) in _context.CssImportedByBundles
                     .OrderBy(kv => _context.CssImporterOrder.TryGetValue(kv.Key, out var order) ? order : 0))
        {
            if (bundles.Count > 1 && cssNode.Loader is null && !_context.Bundles.ContainsKey(cssNode))
            {
                var chunkName = $"common.{chunkIndex:0000}.css";
                sharedCss[cssNode] = chunkName;
                chunkIndex++;
            }
        }

        return sharedCss;
    }

    /// <summary>
    /// Creates CSS bundles for shared CSS chunks.
    /// </summary>
    public void CreateSharedCssBundles(IDictionary<Node, string> sharedCss)
    {
        foreach (var (cssNode, chunkName) in sharedCss)
        {
            if (!_context.CssFragments.TryGetValue(cssNode, out var fragment))
            {
                continue;
            }

            // Create a new node for the shared chunk
            var chunkNode = new Node(
                Path.Combine(Path.GetDirectoryName(cssNode.FileName)!, chunkName),
                cssNode.Bytes) { PostOrderIndex = cssNode.PostOrderIndex };

            // Create a CssBundle for the shared chunk, which only consists of the import
            // of the original stylesheet.
            var bundle = new CssBundle(_context, chunkNode, BundleFlags.Shared);
            var import = new CssImport("", cssNode.FileName);
            var chunk = new CssFragment(chunkNode, CssWriter.Empty, new Dictionary<string, Node>(), [import], new Dictionary<CssImport, Node> { [import] = cssNode })
            {
                ContentHash = fragment.ContentHash,
            };

            _context.CssFragments.TryAdd(chunkNode, chunk);
            _context.Bundles.TryAdd(chunkNode, bundle);

            // Update the CSS imports to point to the shared chunk
            _context.CssImports[cssNode] = bundle;
        }
    }
}
