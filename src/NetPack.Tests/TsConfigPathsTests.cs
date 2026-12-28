namespace NetPack.Tests;

using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack.Graph;
using Xunit;

/// <summary>The aliases of a <c>tsconfig.json</c>, wherever they are declared.</summary>
public class TsConfigPathsTests
{
    /// <summary>The first target of a specifier relative to the project.</summary>
    private static string? Resolve(string specifier, params (string, string)[] files)
    {
        using var project = new TestProject(files);
        var target = TsConfigPaths.Load(project.PathOf("tsconfig.json"))?.Resolve(specifier).FirstOrDefault();
        return target is null ? null : Path.GetRelativePath(project.Source, target).Replace('\\', '/');
    }

    private const string Paths = """{ "compilerOptions": { "paths": { "@/*": ["./lib/*"] } } }""";

    [Theory]
    [InlineData("./base/tsconfig.json")]
    [InlineData("./base/tsconfig")]
    [InlineData("./base")]
    [InlineData("shared-config/tsconfig.json")]
    [InlineData("shared-config")]
    public void Paths_are_inherited(string parent)
        => Assert.EndsWith("/lib/a", Resolve("@/a",
            ("tsconfig.json", $$"""{ /* a comment */ "extends": "{{parent}}", }"""),
            ("base/tsconfig.json", Paths),
            ("node_modules/shared-config/tsconfig.json", Paths)));

    [Fact]
    public void Paths_are_relative_to_the_file_with_them()
        => Assert.Equal("a/b/lib/x", Resolve("@/x",
            ("tsconfig.json", """{ "extends": "./a/tsconfig.json" }"""),
            ("a/tsconfig.json", """{ "extends": "./b/tsconfig.json" }"""),
            ("a/b/tsconfig.json", Paths)));

    [Fact]
    public void Base_url_is_relative_to_the_file_with_it()
    {
        Assert.Equal("a/src/lib/x", Resolve("@/x",
            ("tsconfig.json", Paths[..^1] + """, "extends": "./a/tsconfig.json" }"""),
            ("a/tsconfig.json", """{ "compilerOptions": { "baseUrl": "src" } }""")));
        Assert.Equal("src/lib/x", Resolve("@/x",
            ("tsconfig.json", """{ "extends": "./a/tsconfig.json", "compilerOptions": { "baseUrl": "src" } }"""),
            ("a/tsconfig.json", Paths)));
    }

    [Fact]
    public void Own_paths_replace_the_inherited_ones()
    {
        (string, string)[] files =
        [
            ("tsconfig.json", """{ "extends": "./base.json", "compilerOptions": { "paths": { "#/*": ["./own/*"] } } }"""),
            ("base.json", Paths),
        ];

        Assert.Equal("own/x", Resolve("#/x", files));
        Assert.Null(Resolve("@/x", files));
    }

    [Fact]
    public void Last_of_several_parents_wins()
        => Assert.Equal("b/lib/x", Resolve("@/x",
            ("tsconfig.json", """{ "extends": ["./a/tsconfig.json", "./b/tsconfig.json", "./missing.json"] }"""),
            ("a/tsconfig.json", Paths),
            ("b/tsconfig.json", Paths)));

    [Fact]
    public void Parents_that_extend_each_other_are_no_problem()
    {
        Assert.Null(Resolve("@/x", ("tsconfig.json", """{ "extends": "./tsconfig.json" }""")));
        Assert.Equal("lib/x", Resolve("@/x",
            ("tsconfig.json", """{ "extends": "./a.json" }"""),
            ("a.json", """{ "extends": "./b.json" }"""),
            ("b.json", Paths[..^1] + """, "extends": "./a.json" }""")));
    }

    [Fact]
    public void Broken_parent_is_ignored()
        => Assert.Equal("lib/x", Resolve("@/x", ("tsconfig.json", Paths[..^1] + """, "extends": "./a.json" }"""), ("a.json", "{ nope")));

    [Fact]
    public void Parent_may_refer_to_the_project()
        => Assert.Equal("src/x", Resolve("@/x",
            ("tsconfig.json", """{ "extends": "./a/base.json" }"""),
            ("a/base.json", """{ "compilerOptions": { "paths": { "@/*": ["${configDir}/src/*"] } } }""")));

    [Fact]
    public void References_are_used_if_there_is_nothing_else()
    {
        (string, string) app = ("tsconfig.app.json", """{ "extends": "./base/tsconfig.json" }""");
        (string, string) tools = ("tsconfig.node.json", "{}");
        const string references = """ "references": [{ "path": "./tsconfig.node.json" }, { "path": "./tsconfig.app.json" }] }""";

        Assert.Equal("base/lib/x", Resolve("@/x", ("tsconfig.json", """{ "files": [], """ + references), app, tools, ("base/tsconfig.json", Paths)));
        Assert.Null(Resolve("@/x", ("tsconfig.json", "{" + references), app, tools, ("base/tsconfig.json", Paths)));
    }

    [Fact]
    public async Task Bundles_a_monorepo_with_a_shared_configuration()
    {
        using var project = new TestProject(
            ("tsconfig.base.json", """{ "compilerOptions": { "baseUrl": ".", "paths": { "@lib/*": ["packages/lib/src/*"] } } }"""),
            ("apps/web/package.json", "{}"),
            ("apps/web/tsconfig.json", """{ "extends": "../../tsconfig.base.json" }"""),
            ("apps/web/main.ts", "import { a } from '@lib/a'; console.log(a);"),
            // Has a configuration without paths, for which the one above it counts.
            ("packages/lib/src/tsconfig.json", """{ "compilerOptions": { "strict": true } }"""),
            ("packages/lib/tsconfig.json", """{ "extends": "../../tsconfig.base.json" }"""),
            ("packages/lib/src/a.ts", "import { b } from '@lib/b'; export const a = `a${b}`;"),
            ("packages/lib/src/b.ts", "export const b = 'b';"));

        await project.Bundle("apps/web/main.ts", new BundleOptions { Minify = true });
        Assert.Equal("ab", await project.Run("import './main.js';") ?? "ab");
    }
}
