namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Commands;
using Xunit;

/// <summary>Instead of a directory there can be a name for the output.</summary>
public class OutputFileTests
{
    private static async Task<IReadOnlyDictionary<string, string>> Write(TestProject project, string entry, string name, BundleOptions? options = null)
    {
        await Bundler.WriteToFileAsync(project.PathOf(entry), Path.Combine(project.Root, "lib", name), options);
        return TestProject.ReadAll(Path.Combine(project.Root, "lib"));
    }

    [Theory]
    [InlineData("main.ts", "my-lib.min.js")]
    [InlineData("main.ts", "main.mjs")]
    [InlineData("main.css", "theme.css")]
    public async Task The_entry_point_is_written_to_the_file(string entry, string name)
    {
        using var project = new TestProject(("main.ts", "export const a: number = 1;"), ("main.css", "a { color: red }"));
        var files = await Write(project, entry, name);

        Assert.Equal([name], files.Keys);
    }

    [Theory]
    [InlineData("[name]", false)]
    [InlineData("[name]-[hash]", true)]
    public async Task Everything_else_is_next_to_it(string names, bool minify)
    {
        using var project = new TestProject(
            ("main.js", "import url from './a.txt'; import('./lazy.js').then(m => m.show(url));"),
            // Knows the entry point by its new name.
            ("lazy.js", "export const show = (url) => import('./main.js').then(() => console.log('lazy', url.slice(-4)));"),
            ("a.txt", "TEXT"));
        var files = await Write(project, "main.js", "app.js", new() { EntryNames = names, Minify = minify });

        Assert.Equal(3, files.Count);
        Assert.Contains("app.js", files.Keys);
        var lazy = files.Keys.Single(m => m.StartsWith("lazy", StringComparison.Ordinal));
        Assert.Equal(names.Contains("hash"), lazy != "lazy.js");
        Assert.Contains($"./{lazy}", files["app.js"]);
        Assert.Contains("./app.js", files[lazy]);
        Assert.Contains(files, m => m.Value == "TEXT");
    }

    [Fact]
    public async Task Nothing_else_gets_that_name()
    {
        using var project = new TestProject(
            ("main.js", "import('./app.js').then(m => console.log(m.text));"),
            ("app.js", "export const text = 'chunk';"));
        var files = await Write(project, "main.js", "App.js");

        Assert.Equal(["App.js", "app-2.js"], files.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("./app-2.js", files["App.js"]);
    }

    [Fact]
    public async Task A_page_needs_a_directory()
    {
        using var project = new TestProject(("index.html", "<!doctype html><script src=\"./main.js\"></script>"), ("main.js", "a()"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Write(project, "index.html", "app.html"));
        Assert.False(Directory.Exists(Path.Combine(project.Root, "lib")));
    }

    [Fact]
    public async Task The_file_must_not_be_a_directory()
    {
        using var project = new TestProject(("main.js", "a()"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Bundler.WriteToFileAsync(project.PathOf("main.js"), project.Root));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Bundler.WriteToFileAsync(project.PathOf("main.js"), project.Root + "/lib/"));
    }

    [Fact]
    public async Task The_source_map_belongs_to_the_file()
    {
        using var project = new TestProject(("main.js", "console.log(1)"));
        var files = await Write(project, "main.js", "app.min.js", MiniProject.AllKinds["esm-map"]);

        Assert.Equal(["app.min.js", "app.min.js.map"], files.Keys.Order(StringComparer.Ordinal));
        Assert.EndsWith("//# sourceMappingURL=app.min.js.map\n", files["app.min.js"]);
        Assert.Contains("\"file\":\"app.min.js\"", files["app.min.js.map"]);
    }

    [Fact]
    public async Task The_command_creates_the_directory()
    {
        using var project = new TestProject(("main.js", "console.log(1)"));
        await new BundleCommand { FilePaths = [project.PathOf("main.js")], OutFile = Path.Combine(project.Root, "lib", "x", "app.js") }.Run();

        Assert.True(File.Exists(Path.Combine(project.Root, "lib", "x", "app.js")));
    }

    [Fact]
    public async Task The_command_needs_a_directory_for_several_entry_points()
    {
        using var project = new TestProject(("a.js", "a()"), ("b.js", "b()"));
        var command = new BundleCommand { FilePaths = [project.PathOf("a.js"), project.PathOf("b.js")], OutFile = Path.Combine(project.Root, "lib", "app.js") };

        Assert.Contains("single entry point", (await Assert.ThrowsAsync<InvalidOperationException>(command.Run)).Message);
        Assert.False(Directory.Exists(Path.Combine(project.Root, "lib")));
    }

    [Fact]
    public async Task The_command_does_not_accept_a_directory_as_well()
    {
        using var project = new TestProject(("main.js", "a()"));
        var command = new BundleCommand { FilePaths = [project.PathOf("main.js")], OutDir = "dist", OutFile = "dist/app.js" };

        Assert.Contains("not both", (await Assert.ThrowsAsync<InvalidOperationException>(command.Run)).Message);
    }

    [Theory]
    [InlineData("""{ "outfile": "lib/a.js" }""", "", "--outfile lib/a.js")]
    [InlineData("""{ "outfile": "lib/a.js" }""", "--outdir dist", "--outdir dist")]
    [InlineData("""{ "outdir": "dist" }""", "--outfile lib/a.js", "--outfile lib/a.js")]
    [InlineData("""{ "outfile": "lib/a.js", "presets": ["./base.json"] }""", "", "--outfile lib/a.js")]
    public void Presets_have_one_or_the_other(string preset, string args, string expected)
    {
        using var project = new TestProject(("p.json", preset), ("base.json", """{ "outdir": "base" }"""));
        List<string> input = ["bundle", "a.js", "--preset", project.PathOf("p.json"), .. args.Split(' ', StringSplitOptions.RemoveEmptyEntries)];

        Assert.Equal(["bundle", "a.js", .. expected.Split(' ')], Arguments.Normalize(Assert.Single(PresetArgs.Apply([.. input]))));
    }

    [Fact]
    public void Variants_do_not_replace_each_other()
    {
        using var project = new TestProject(("p.json", """{ "outfile": "lib/a.js", "variants": { "x": {}, "y": { "outfile": "y.js" }, "z": { "outdir": "z" } } }"""));
        var separator = Path.DirectorySeparatorChar;

        Assert.Equal(
            [$"--outfile lib{separator}x{separator}a.js", "--outfile y.js", "--outdir z"],
            PresetArgs.Apply(["bundle", "a.js", "--preset", project.PathOf("p.json")]).Select(m => string.Join(' ', m.Skip(2))));
    }
}
