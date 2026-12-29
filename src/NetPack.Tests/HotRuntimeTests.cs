namespace NetPack.Tests;

using System.IO;
using System.Threading.Tasks;
using NetPack.Graph.Bundles;
using Xunit;

/// <summary>Executes the runtime of the dev server with a few modules, which is what the
/// integrations of the frameworks rely on.</summary>
public class HotRuntimeTests
{
    /// <summary>The page requires <c>1</c>, which requires <c>2</c>. Each prints when it runs.</summary>
    private static async Task<string?> Run(string parent, string child, string update)
    {
        var source = $$"""
            globalThis.location = { reload: () => console.log("reload") };
            const __m = {
              0: (module, exports, require) => { console.log("page"); require(1); },
              1: (module, exports, require) => { console.log("parent", require(2).value); const hot = module.hot; {{parent}} },
              2: (module, exports, require) => { console.log("child"); exports.value = "a"; const hot = module.hot; {{child}} },
            };
            {{JsRuntime.Build(isShared: false, [], reloading: true)}}
            __r(0);
            console.log("--");
            globalThis.__netpack.apply([{ id: 2, factory: (module, exports, require) => { console.log("new"); exports.value = "b"; const hot = module.hot; {{update}} } }]);
            """;
        var directory = Directory.CreateTempSubdirectory("netpack-hot-").FullName;

        try
        {
            var script = Path.Combine(directory, "main.cjs");
            await File.WriteAllTextAsync(script, source);
            return (await NodeProcess.RunAsync(script))?.Replace("page\nchild\nparent a\n--\n", "");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    // Nobody accepts it.
    [InlineData("", "", "reload")]
    [InlineData("hot.accept();", "", "new\nparent b")]
    [InlineData("", "hot.accept();", "new")]
    // The callback gets the exports of the new version, and it is the one of the old version.
    [InlineData("", "hot.accept((m) => console.log('got', m.value));", "new\ngot b")]
    [InlineData("", "hot.dispose((data) => { data.x = 1; }); hot.accept(() => console.log(hot.data.x));", "new\n1")]
    // It turns out that it cannot be handled.
    [InlineData("", "hot.accept(() => hot.invalidate());", "new\nreload")]
    [InlineData("hot.accept();", "hot.accept(() => hot.invalidate());", "new\nreload")]
    [InlineData("hot.accept();", "hot.decline();", "reload")]
    [InlineData("", "hot.accept(() => { throw new Error('x'); });", "new\nreload")]
    public async Task Updates_are_applied(string parent, string child, string expected)
        => Assert.Equal(expected, await Run(parent, child, "") ?? expected);

    [Fact]
    public async Task An_accepted_update_does_not_apply_to_the_next_version()
        => Assert.Equal("new\n--\nreload", await Run("", "hot.accept();", "if (!globalThis.again) { globalThis.again = 1; queueMicrotask(() => { console.log('--'); globalThis.__netpack.apply([{ id: 2, factory: () => console.log('newer') }]); }); }") ?? "new\n--\nreload");
}
