namespace NetPack.Graph;

using NetPack.Assets;

public sealed class Asset(Node root, string type, byte[] content, string hash = "", string? staticPath = null)
{
    public Node Root => root;

    public string Type => type;

    public string Hash => hash;

    public byte[] Content => content;

    /// <summary>
    /// The path within the output directory for a file of the <c>public/</c> folder, which
    /// is copied as it is. Null for everything that is referenced by a module.
    /// </summary>
    public string? StaticPath => staticPath;

    public string GetFileName()
    {
        if (StaticPath is not null)
        {
            return StaticPath;
        }

        var name = Path.GetFileNameWithoutExtension(Root.FileName);

        // A `?format=` variant changes the output extension (e.g. importing a
        // .png with `?format=webp` emits a .webp file); everything else keeps
        // the source file's own extension, same as before variants existed.
        var ext = Root.VariantFormat is not null ? $".{Root.VariantFormat}" : Path.GetExtension(Root.FileName);

        if (!string.IsNullOrEmpty(Hash))
        {
            return $"{name}.{Hash}{ext}";
        }

        return $"{name}{ext}";
    }

    public async Task<Stream> CreateStream(OutputOptions options)
    {
        if (StaticPath is not null)
        {
            return new MemoryStream(Content);
        }

        var processor = AssetProcessorFactory.GetProcessor(Type);
        var src = await processor.ProcessAsync(this, options);
        return src;
    }
}
