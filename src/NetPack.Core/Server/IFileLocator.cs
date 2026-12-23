namespace NetPack.Server;

interface IFileLocator
{
    bool HasFile(string fullPath);

    bool HasDirectory(string fullPath);

    /// <summary>The directories of all files that are part of the result.</summary>
    IEnumerable<string> Directories => [];
}
