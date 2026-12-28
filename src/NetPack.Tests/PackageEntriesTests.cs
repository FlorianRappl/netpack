namespace NetPack.Tests;

using System.Linq;
using System.Threading.Tasks;
using NetPack;
using Xunit;

/// <summary>
/// A package that has both <c>module</c> and <c>main</c> must be part of the output once.
/// </summary>
public class PackageEntriesTests
{
    private static readonly (string, string)[] Package =
    [
        ("node_modules/pkg/package.json", """{ "name": "pkg", "version": "1.0.0", "main": "cjs.js", "module": "esm.js" }"""),
        ("node_modules/pkg/cjs.js", "exports.kind = 'COMMONJS'; exports.unused = 'UNUSED';"),
        ("node_modules/pkg/esm.js", "export { unused } from './more.js'; export const kind = 'ESMODULE';"),
        ("node_modules/pkg/more.js", "export const unused = 'UNUSED';"),
    ];

    private static async Task<string> Bundle(params (string, string)[] files)
    {
        using var project = new TestProject([.. files, .. Package]);
        var result = await project.Bundle("main.js", new BundleOptions());
        return string.Join("\n", result.OrderBy(m => m.Key).Select(m => m.Value));
    }

    [Fact]
    public async Task Imports_alone_use_the_es_module()
    {
        var output = await Bundle(("main.js", "import { kind } from 'pkg'; import './other.js'; console.log(kind);"), ("other.js", "import { kind } from 'pkg'; console.log(kind);"));
        Assert.Contains("ESMODULE", output);
        Assert.DoesNotContain("COMMONJS", output);
    }

    [Theory]
    [InlineData("import { kind } from 'pkg'; import './other.cjs'; console.log(kind);", "console.log(require('pkg').kind);")]
    [InlineData("import './other.cjs'; import('pkg').then(m => console.log(m.kind));", "console.log(require('pkg').kind);")]
    [InlineData("import './other.cjs'; import('./lazy.js');", "console.log(require('pkg').kind);")]
    [InlineData("import './other.cjs';", "console.log(require('pkg').kind);")]
    public async Task A_single_require_decides_for_all(string main, string other)
    {
        var output = await Bundle(("main.js", main), ("other.cjs", other), ("lazy.js", "import { kind } from 'pkg'; console.log(kind);"));
        Assert.Contains("COMMONJS", output);
        Assert.DoesNotContain("ESMODULE", output);
        Assert.Single(output.Split("UNUSED").Skip(1));
    }

    [Fact]
    public async Task What_others_need_from_the_unused_module_stays()
    {
        var output = await Bundle(("main.js", "import { kind } from 'pkg'; import './other.cjs'; import { unused } from 'pkg/more.js'; console.log(kind, unused);"), ("other.cjs", "require('pkg');"));
        Assert.DoesNotContain("ESMODULE", output);
        Assert.Equal(2, output.Split("UNUSED").Length - 1);
    }
}
