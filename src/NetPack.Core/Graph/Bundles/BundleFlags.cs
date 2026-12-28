namespace NetPack.Graph.Bundles;

[Flags]
public enum BundleFlags
{
    None = 0,
    Primary = 1,
    Shared = 2,
    /// <summary>Consists of a single file that runs on its own, e.g. as a worker.</summary>
    Standalone = 4,
}
