namespace NetPack.Tests;

using NetPack;
using Xunit;

public class OutputDirectoryTests
{
    [Theory]
    [InlineData(".")]
    [InlineData("src")]
    [InlineData("src/..")]
    [InlineData("..")]
    [InlineData("other")] // where the build was started
    public void Sources_are_never_deleted(string outdir)
    {
        using var project = new TestProject();
        project.Edit("app/src/main.js", "");
        project.Edit("app/other/x.js", "");
        var root = project.PathOf("app");

        Assert.Throws<InvalidOperationException>(() =>
            OutputDirectory.Clean(Path.Combine(root, outdir), [Path.Combine(root, "src/main.js")], outdir == "other" ? Path.Combine(root, "other") : root));
        Assert.True(File.Exists(Path.Combine(root, "src/main.js")));
        Assert.True(File.Exists(Path.Combine(root, "other/x.js")));
    }

    [Theory]
    [InlineData("dist")]
    [InlineData("src/dist")]
    [InlineData("../dist")]
    [InlineData("..dist")]
    [InlineData("missing")]
    public void Output_is_deleted(string outdir)
    {
        using var project = new TestProject();
        project.Edit("app/src/main.js", "");
        var root = project.PathOf("app");
        var directory = Path.Combine(root, outdir);

        if (outdir != "missing")
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "old.js"), "");
        }

        OutputDirectory.Clean(directory, [Path.Combine(root, "src/main.js")], root);

        Assert.False(Directory.Exists(directory));
        Assert.True(File.Exists(Path.Combine(root, "src/main.js")));
    }
}
