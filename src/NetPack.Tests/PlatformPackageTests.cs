namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

/// <summary>A platform is only supported if it is mentioned in all places that need it.</summary>
public class PlatformPackageTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var directory = AppContext.BaseDirectory;

        while (!File.Exists(Path.Combine(directory, "platform.sh")))
        {
            directory = Path.GetDirectoryName(directory)!;
        }

        return directory;
    }

    private static string Read(string path) => File.ReadAllText(Path.Combine(Root, path));

    private static string[] Find(string path, string pattern, string? part = null)
        => [.. Regex.Matches(part ?? Read(path), pattern, RegexOptions.Multiline).Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal)];

    [Fact]
    public void All_supported_platforms_are_built_and_published()
    {
        var expected = Find("src/npm/dev/platform.ts", "^  \"[a-z0-9 ]+ LE\": \"@netpack/(.*)\"");
        Assert.Contains("osx-x64", expected);

        Assert.Equal(expected, Find("src/npm/dev/update.mjs", "\"@netpack/(.*)\""));
        Assert.Equal(expected, Find("src/npm/netpack/package.json", "\"@netpack/(.*)\":"));
        Assert.Equal(expected, Find(".github/workflows/ci.yml", "- rid: (.*)$"));
        Assert.Equal(expected, Find(".github/workflows/publish.yml", "- rid: (\\S+)"));
        Assert.Equal(expected, Find("README.md", "^- \\[x\\] .* \\(`([a-z0-9-]+)`\\) \\[npm"));

        var loops = Regex.Matches(Read(".github/workflows/publish.yml"), "for rid in (.*); do");
        Assert.Equal(2, loops.Count);
        Assert.All(loops, loop => Assert.Equal(expected, loop.Groups[1].Value.Split(' ').Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("osx-x64", "darwin", "x64")]
    [InlineData("osx-arm64", "darwin", "arm64")]
    [InlineData("linux-x64", "linux", "x64")]
    [InlineData("linux-arm64", "linux", "arm64")]
    [InlineData("win-x64", "win32", "x64")]
    [InlineData("win-arm64", "win32", "arm64")]
    public void Package_is_installed_on_its_platform(string name, string os, string cpu)
    {
        using var json = JsonDocument.Parse(Read($"src/npm/@netpack/{name}/package.json"));
        Assert.Equal($"@netpack/{name}", json.RootElement.GetProperty("name").GetString());
        Assert.Equal(os, json.RootElement.GetProperty("os")[0].GetString());
        Assert.Equal(cpu, json.RootElement.GetProperty("cpu")[0].GetString());
    }
}
