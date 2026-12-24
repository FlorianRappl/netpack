namespace NetPack.Server;

interface IFileLocator
{
    bool HasFile(string fullPath);

    bool HasDirectory(string fullPath);

    /// <summary>Whether the build had errors. Its files are to be watched, as one of them
    /// is going to be corrected, but there is no output to be used.</summary>
    bool HasFailed => false;

    /// <summary>The directories of all files that are part of the result.</summary>
    IEnumerable<string> Directories => [];
}
