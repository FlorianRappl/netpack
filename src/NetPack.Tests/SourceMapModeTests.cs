namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using NetPack;
using NetPack.Commands;
using NetPack.Graph;
using Xunit;

/// <summary>A source map can be next to the bundle, a part of it, or kept private.</summary>
public class SourceMapModeTests
{
    private const string Comment = "//# sourceMappingURL=";
    private const string DataUri = "data:application/json;base64,";

    private static TestProject CreateProject() => new(
        ("main.js", "import('./lazy.js').then(m => console.log(m.text));"),
        ("lazy.js", "export const text = 'lazy'; // a remark"));

    private static JsonElement Read(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement ReadInline(string code)
        => Read(Encoding.UTF8.GetString(Convert.FromBase64String(code[(code.LastIndexOf(DataUri, StringComparison.Ordinal) + DataUri.Length)..].Trim())));

    [Theory]
    [InlineData("[name]")]
    [InlineData("[name]-[hash]")]
    public async Task Linked_maps_are_next_to_the_bundle(string names)
    {
        using var project = CreateProject();
        var files = await project.Bundle("main.js", new() { SourceMaps = SourceMapMode.Linked, EntryNames = names });
        var scripts = files.Keys.Where(m => m.EndsWith(".js")).ToList();

        Assert.Equal(2, scripts.Count);
        Assert.Equal(4, files.Count);
        Assert.All(scripts, name =>
        {
            Assert.EndsWith($"{Comment}{name}.map\n", files[name]);
            Assert.Equal(name, Read(files[$"{name}.map"]).GetProperty("file").GetString());
        });
    }

    [Theory]
    [InlineData("[name]", false)]
    [InlineData("[name]-[hash]", true)]
    public async Task Inline_maps_are_in_the_bundle(string names, bool minify)
    {
        using var project = CreateProject();
        var files = await project.Bundle("main.js", new() { SourceMaps = SourceMapMode.Inline, EntryNames = names, Minify = minify });
        var linked = await project.Bundle("main.js", new() { SourceMaps = SourceMapMode.Linked, EntryNames = "[name]", Minify = minify });

        Assert.Equal(2, files.Count);
        Assert.All(files, file =>
        {
            Assert.EndsWith(".js", file.Key);
            Assert.Contains($"\n{Comment}{DataUri}", file.Value);
        });

        var lazy = ReadInline(files.Single(m => m.Key.StartsWith("lazy")).Value);
        var expected = Read(linked["lazy.js.map"]);
        Assert.False(lazy.TryGetProperty("file", out _));
        Assert.Equal(expected.GetProperty("mappings").GetString(), lazy.GetProperty("mappings").GetString());
        Assert.Contains("a remark", lazy.GetProperty("sourcesContent")[0].GetString());
    }

    [Theory]
    [InlineData("[name]")]
    [InlineData("[name]-[hash]")]
    public async Task External_maps_are_not_mentioned(string names)
    {
        using var project = CreateProject();
        var files = await project.Bundle("main.js", new() { SourceMaps = SourceMapMode.External, EntryNames = names });
        var scripts = files.Where(m => m.Key.EndsWith(".js")).ToList();

        Assert.Equal(2, scripts.Count);
        Assert.All(scripts, file =>
        {
            Assert.DoesNotContain("sourceMappingURL", file.Value);
            Assert.Equal(file.Key, Read(files[$"{file.Key}.map"]).GetProperty("file").GetString());
        });
    }

    [Fact]
    public async Task There_are_no_maps_by_default()
    {
        using var project = CreateProject();
        var files = await project.Bundle("main.js");

        Assert.All(files, file => Assert.EndsWith(".js", file.Key));
        Assert.All(files, file => Assert.DoesNotContain("sourceMappingURL", file.Value));
    }

    [Theory]
    [InlineData(SourceMapMode.Linked)]
    [InlineData(SourceMapMode.Inline)]
    public async Task The_original_code_can_be_left_out(SourceMapMode mode)
    {
        using var project = CreateProject();
        var files = await project.Bundle("main.js", new() { SourceMaps = mode, SourcesContent = false });
        var map = mode == SourceMapMode.Inline ? ReadInline(files["lazy.js"]) : Read(files["lazy.js.map"]);

        Assert.False(map.TryGetProperty("sourcesContent", out _));
        Assert.Contains("lazy.js", map.GetProperty("sources").EnumerateArray().Select(m => m.GetString()));
        Assert.NotEmpty(map.GetProperty("mappings").GetString()!);
    }

    [Theory]
    [InlineData("true", SourceMapMode.Linked)]
    [InlineData("linked", SourceMapMode.Linked)]
    [InlineData("Inline", SourceMapMode.Inline)]
    [InlineData("external", SourceMapMode.External)]
    [InlineData("false", SourceMapMode.None)]
    [InlineData("none", SourceMapMode.None)]
    public void The_mode_is_an_option(string value, SourceMapMode expected) => Assert.Equal(expected, BundleCommand.ParseSourceMap(value));

    [Fact]
    public void An_unknown_mode_is_an_error()
        => Assert.Contains("linked, inline, external", Assert.Throws<InvalidOperationException>(() => BundleCommand.ParseSourceMap("both")).Message);

    [Theory]
    [InlineData("""{ "sourcemap": true }""", "", "--sourcemap=true")]
    [InlineData("""{ "sourcemap": false }""", "", "--sourcemap=false")]
    [InlineData("""{ "sourcemap": "inline", "sourcesContent": false }""", "", "--sourcemap=inline --no-sources-content")]
    [InlineData("""{ "sourcemap": "inline", "sourcesContent": true }""", "--sourcemap", "--sourcemap=true")]
    [InlineData("""{ "sourcesContent": false }""", "--no-sources-content", "--no-sources-content")]
    [InlineData("""{ "sourcesContent": false }""", "--sources-content", "--sources-content")]
    public void Presets_support_the_modes(string preset, string args, string expected)
    {
        using var project = new TestProject(("p.json", preset));
        List<string> input = ["bundle", "a.js", "--preset", project.PathOf("p.json"), .. args.Split(' ', StringSplitOptions.RemoveEmptyEntries)];

        Assert.Equal(["bundle", "a.js", .. expected.Split(' ')], Arguments.Normalize(Assert.Single(PresetArgs.Apply([.. input]))));
    }
}
