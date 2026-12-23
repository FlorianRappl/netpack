namespace NetPack.Graph.Bundles;

using System.Text;

public sealed class CssBundle(BundlerContext context, Node root, BundleFlags flags) : Bundle(context, root, flags)
{
    public override Task<Stream> CreateStream(OutputOptions options)
    {
        var signature = _context.RenderCache is not null ? GetSignature(options) : null;

        if (signature is not null && _context.RenderCache?.Get(Root.Key, signature) is { } cached)
        {
            return Task.FromResult<Stream>(new MemoryStream(cached));
        }

        var src = new MemoryStream();
        Stringify(src, options);
        src.Position = 0;

        if (signature is not null)
        {
            _context.RenderCache?.Put(Root.Key, signature, src.ToArray());
        }

        return Task.FromResult<Stream>(src);
    }

    /// <summary>Stands for all that the output is made from: the stylesheet, how it is
    /// written and the files it refers to. Null if the bundle has to be rendered.</summary>
    private string? GetSignature(OutputOptions options)
    {
        var parts = new List<string> { options.IsOptimizing.ToString() };
        var pending = new List<Node> { Root };

        for (var i = 0; i < pending.Count; i++)
        {
            if (!_context.CssFragments.TryGetValue(pending[i], out var fragment) || fragment.ContentHash is null)
            {
                return null;
            }

            parts.Add(fragment.ContentHash);
            parts.AddRange(fragment.Replacements.Values.Select(node => GetUrl(node, options)));
            pending.AddRange(fragment.ImportedSheets.Values.Where(m => !pending.Contains(m)));
        }

        return Hash.OfContent(Name, string.Join('\n', parts));
    }

    private string GetUrl(Node node, OutputOptions options)
        => TryGetInlineDataUri(node, options) ?? Helpers.PublicUrl(options.PublicPath, GetReference(node));

    private void Stringify(MemoryStream ms, OutputOptions options)
    {
        if (_context.CssFragments.ContainsKey(Root))
        {
            using var writer = new StreamWriter(ms, Encoding.UTF8, -1, true);
            writer.Write(CssWriter.Write(_context, Root, options.IsOptimizing, node => GetUrl(node, options)));
        }
    }
}
