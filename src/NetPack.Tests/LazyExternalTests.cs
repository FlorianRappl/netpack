namespace NetPack.Tests;

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using Xunit;

/// <summary>
/// An external that is only used by <c>import()</c> must not be loaded with the bundle.
/// </summary>
public class LazyExternalTests
{
    private static async Task<IReadOnlyDictionary<string, string>> Bundle(ModuleFormat format, params (string, string)[] files)
    {
        using var project = new TestProject(files);
        return await project.Bundle("main.js", new BundleOptions { Externals = ["ext"], Format = format, Platform = Platform.Node });
    }

    [Theory]
    [InlineData(ModuleFormat.Esm)]
    [InlineData(ModuleFormat.CommonJs)]
    [InlineData(ModuleFormat.Umd)]
    [InlineData(ModuleFormat.SystemJs)]
    public async Task Only_import_expression_refers_to_it(ModuleFormat format)
    {
        var files = await Bundle(format, ("main.js", "export const load = () => import('ext'); export const fs = () => import('fs');"));
        Assert.Single(files["main.js"].Split("\"ext\"").Skip(1));
        Assert.Single(files["main.js"].Split("fs\"").Skip(1));
    }

    [Fact]
    public async Task It_is_loaded_where_someone_else_needs_it()
    {
        var files = await Bundle(ModuleFormat.Esm, ("main.js", "import './other.js'; import('ext'); import('./lazy.js');"), ("other.js", "import { a } from 'ext'; console.log(a);"), ("lazy.js", "import('ext'); console.log(1)"));
        Assert.Contains("from \"ext\"", files["main.js"]);
        Assert.DoesNotContain("from \"ext\"", files["lazy.js"]);
    }
}
