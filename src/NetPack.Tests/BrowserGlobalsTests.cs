namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Graph.Bundles;
using NetPack.Syntax;
using Xunit;

/// <summary>
/// On the web there is no <c>__dirname</c>/<c>__filename</c>; netpack defines them
/// per module so CommonJS packages that reference them don't throw. Node/Deno leave
/// them to the runtime.
/// </summary>
public class BrowserGlobalsTests
{
    [Fact]
    public async Task Web_defines_dirname_and_filename_when_referenced()
    {
        var output = await Bundle(Platform.Web, "export const d = __dirname;\nexport const f = __filename;");

        Assert.Contains("var __dirname", output);   // both are emitted in one `var` statement
        Assert.Contains("__filename", output);
        Assert.Contains("/main.js", output);         // __filename is the module's path
        AssertValid(output);
    }

    [Fact]
    public async Task Web_leaves_dirname_property_access_untouched()
    {
        // Only free identifier references are shimmed — an object property named
        // __dirname must survive as a property.
        var output = await Bundle(Platform.Web,
            "const o = { __dirname: 5 };\nexport const v = o.__dirname;\nexport const d = __dirname;");

        Assert.Contains("var __dirname", output);   // the shim
        Assert.Contains(".__dirname", output);      // the property access is intact
        AssertValid(output);
    }

    [Fact]
    public async Task Web_does_not_define_when_not_referenced()
    {
        var output = await Bundle(Platform.Web, "export const x = 1;");
        Assert.DoesNotContain("__dirname", output);
    }

    [Fact]
    public async Task Node_takes_dirname_from_the_bundle()
    {
        // An ES module on Node does not have it, so CommonJS code would fail there.
        var output = await Bundle(Platform.Node, "module.exports = __dirname;");
        Assert.Contains("var __dirname = import.meta.dirname;", output);
        Assert.DoesNotContain("__filename", output);
        AssertValid(output);
    }

    [Fact]
    public async Task Node_leaves_dirname_to_the_runtime_in_commonjs_output()
    {
        var output = await Bundle(Platform.Node, "module.exports = __dirname;", ModuleFormat.CommonJs);
        Assert.DoesNotContain("var __dirname", output);
        AssertValid(output);
    }

    [Theory]
    [InlineData(Platform.Web)]
    [InlineData(Platform.Node)]
    public async Task Own_dirname_of_a_module_is_kept(Platform platform)
    {
        // The usual replacement in ES modules, which must not be declared twice.
        var output = await Bundle(platform, "const __dirname = new URL('.', import.meta.url).pathname; export const d = __dirname;");
        Assert.DoesNotContain("var __dirname", output);
        AssertValid(output);
    }

    private static void AssertValid(string js)
        => Assert.Empty(Parser.ParseModule(js, "out.js", new ParserOptions { Tolerant = true }).Diagnostics);

    private static async Task<string> Bundle(Platform platform, string mainContent, ModuleFormat format = ModuleFormat.Esm)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netpack-globals-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "package.json"), "{}");
            await File.WriteAllTextAsync(Path.Combine(dir, "main.js"), mainContent);

            using var graph = await Traverse.From(
                Path.Combine(dir, "main.js"), Array.Empty<string>(), Array.Empty<string>(), platform: platform);
            var bundle = graph.Context.Bundles.Values.OfType<JsBundle>().First(b => b.IsPrimary);
            return bundle.Stringify(new OutputOptions { IsOptimizing = false, IsReloading = false, Format = format });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
