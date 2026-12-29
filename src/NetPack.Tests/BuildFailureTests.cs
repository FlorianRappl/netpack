namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetPack.Commands;
using NetPack.Graph;
using NetPack.Graph.Writers;
using NetPack.Server;
using NetPack.Syntax;
using Xunit;

/// <summary>A project with errors must not look like one that was built.</summary>
public class BuildFailureTests
{
    private static async Task<BuildMessage[]> GetMessages(params (string, string)[] files)
    {
        using var project = new TestProject(files);
        using var graph = await Traverse.From(project.PathOf(files[0].Item1), [], [], quiet: true);
        Assert.Equal(graph.Context.HasErrors, graph.Context.Messages.Any(m => m.Severity == DiagnosticSeverity.Error));
        return [.. graph.Context.Messages];
    }

    [Theory]
    [InlineData("a.js", "import './nope.js';", "./nope.js")]
    [InlineData("a.js", "import x from 'not-there'; console.log(x);", "not-there")]
    [InlineData("a.js", "export * from './nope.js';", "./nope.js")]
    [InlineData("a.js", "require('./nope.js');", "./nope.js")]
    [InlineData("a.js", "import('./nope.js');", "./nope.js")]
    [InlineData("a.js", "try { require('./nope.js'); } finally { done(); }", "./nope.js")]
    [InlineData("a.js", "try { f(); } catch { require('./nope.js'); }", "./nope.js")]
    [InlineData("a.css", "@import './nope.css';", "./nope.css")]
    [InlineData("a.css", "a { background: url(./nope.png) }", "./nope.png")]
    [InlineData("a.html", "<script src='nope.js'></script>", "nope.js")]
    [InlineData("a.js", "const = 3;", "identifier")]
    public async Task Is_an_error(string name, string source, string text)
    {
        var message = (await GetMessages((name, source))).First();
        Assert.Equal(DiagnosticSeverity.Error, message.Severity);
        Assert.EndsWith(name, message.FileName);
        Assert.Contains(text, message.Text);
    }

    [Theory]
    [InlineData("a.js", "let x; try { x = require('nope'); } catch { x = null; }")]
    [InlineData("a.js", "try { await import('nope'); } catch { }")]
    [InlineData("a.js", "import('nope').catch(() => {});")]
    [InlineData("a.js", "new URL('./nope.png', import.meta.url);")]
    [InlineData("a.html", "<a href='/about'>About</a>")]
    [InlineData("a.html", "<a href='about'>About</a>")]
    [InlineData("a.html", "<script src='/config.js'></script>")]
    [InlineData("a.css", "a { background: url(/nope.png) }")]
    public async Task Is_only_a_warning(string name, string source)
        => Assert.Equal(DiagnosticSeverity.Warning, Assert.Single(await GetMessages((name, source))).Severity);

    [Theory]
    [InlineData("a.js", "console.log(1);")]
    [InlineData("a.js", "if (process.env.NODE_ENV !== 'production') { require('./nope.js'); }")]
    [InlineData("a.html", "<a href='https://example.com'>A</a><a href='#top'>B</a><a href='mailto:a@b.c'>C</a>")]
    public async Task Is_fine(string name, string source) => Assert.Empty(await GetMessages((name, source)));

    [Fact]
    public async Task Mistake_in_a_file_has_a_position()
    {
        var message = (await GetMessages(("main.js", "import './b.js';"), ("b.js", "let a;\nconst x = ;"))).First();
        Assert.EndsWith("b.js", message.FileName);
        Assert.Equal((2, 11), (message.Line, message.Column));
    }

    [Fact]
    public async Task Nothing_is_written_if_there_is_an_error()
    {
        using var project = new TestProject(("main.js", "import './nope.js';"));
        var output = Path.Combine(project.Root, "dist");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "main.js"), "good");

        var error = await Assert.ThrowsAsync<BuildFailedException>(() => Bundler.WriteToDirectoryAsync(project.PathOf("main.js"), output));

        Assert.Single(error.Messages);
        Assert.Equal("Build failed with 1 error.", error.Message);
        Assert.Equal("good", File.ReadAllText(Path.Combine(output, "main.js")));
    }

    [Fact]
    public async Task Result_in_memory_tells_what_is_wrong()
    {
        using var project = new TestProject(("main.js", "import './nope.js';"), ("good.js", "try { require('nope') } catch {}"));

        var bad = await Bundler.BundleAsync(project.PathOf("main.js"));
        Assert.False(bad.Success);
        Assert.Single(bad.Messages);

        var good = await Bundler.BundleAsync(project.PathOf("good.js"));
        Assert.True(good.Success);
        Assert.Single(good.Messages);
    }

    [Fact]
    public async Task Command_only_cleans_and_writes_without_errors()
    {
        using var project = new TestProject(("main.js", "import './other.js';"));
        var output = Path.Combine(project.Root, "dist");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "old.js"), "old");

        Task Run() => new BundleCommand { FilePaths = [project.PathOf("main.js")], OutDir = output, Clean = true }.Run();

        await Assert.ThrowsAsync<BuildFailedException>(Run);
        Assert.Equal(["old.js"], TestProject.ReadAll(output).Keys);

        project.Edit("other.js", "console.log(1);");
        await Run();
        Assert.Equal(["main.js"], TestProject.ReadAll(output).Keys);
    }

    [Fact]
    public async Task Watcher_keeps_the_last_good_result_until_the_mistake_is_corrected()
    {
        using var project = new TestProject(("main.js", "console.log(1);"));
        var finished = new System.Threading.SemaphoreSlim(0);

        async Task<MemoryResultWriter> Build()
        {
            using var graph = await Traverse.From(project.PathOf("main.js"), [], [], quiet: true);
            var writer = new MemoryResultWriter(graph.Context);

            if (!writer.HasFailed)
            {
                await writer.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = true });
            }

            return writer;
        }

        var first = await Build();
        using var watcher = new FileWatcher<MemoryResultWriter>(first, 50, project.Root);
        watcher.Install(async () =>
        {
            var result = await Build();
            finished.Release();
            return result;
        });
        await Task.Delay(100);

        // The file with the mistake is new, i.e. was not part of the last good build.
        project.Edit("b.js", "const x = ;");
        project.Edit("main.js", "import './b.js';");
        Assert.True(await finished.WaitAsync(5000));
        await Task.Delay(300);
        Assert.Same(first, watcher.Result);

        var next = watcher.Next;
        project.Edit("b.js", "console.log('corrected');");
        Assert.Same(next, await Task.WhenAny(next, Task.Delay(5000)));
        Assert.Contains("corrected", System.Text.Encoding.UTF8.GetString(watcher.Result.GetFile("main.js")!));
    }
}
