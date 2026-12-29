namespace NetPack.Tests;

using NetPack.Server;
using Xunit;

/// <summary>How <c>serve</c> and <c>preview</c> find the pages of a site.</summary>
public class SitePagesTests
{
    private static readonly string[] Files = ["index.html", "about/index.html", "plain.html", "both.html", "both/index.html", "a.css", "a b/index.html"];

    [Theory]
    [InlineData("/", "index.html")]
    [InlineData("", "index.html")]
    [InlineData("/about", "about/index.html")]
    [InlineData("/about/", "about/index.html")]
    [InlineData("/about/index.html", "about/index.html")]
    [InlineData("/plain", "plain.html")]
    [InlineData("/both", "both/index.html")]
    [InlineData("/both.html", "both.html")]
    [InlineData("/a.css", "a.css")]
    [InlineData("/a b", "a b/index.html")]
    [InlineData("/missing", null)]
    [InlineData("/missing.css", null)]
    public void Paths_lead_to_files(string path, string? expected)
        => Assert.Equal(expected, SitePages.Find(m => Files.Contains(m), path));

    [Theory]
    [InlineData("/about", "/", "/about")]
    [InlineData("/docs", "/docs", "/")]
    [InlineData("/docs/", "/docs", "/")]
    [InlineData("/docs/about", "/docs/", "/about")]
    [InlineData("/docsother", "/docs", null)]
    [InlineData("/about", "/docs", null)]
    public void The_base_is_removed(string path, string basePath, string? expected)
        => Assert.Equal(expected, SitePages.RemoveBase(path, basePath));
}
