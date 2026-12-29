namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using NetPack.Graph.Writers;
using Xunit;

/// <summary>
/// A watcher keeps a lot from one build for the next one. None of that may be visible: after
/// any sequence of edits the output is the one of a fresh build, byte for byte.
/// </summary>
public class WarmRebuildTests
{
    private const int Modules = 8;
    private const int Steps = 10;

    [Theory]
    [InlineData(1, false, false, false)]
    [InlineData(2, true, false, false)]
    [InlineData(3, false, true, false)]
    [InlineData(4, true, true, false)]
    [InlineData(5, false, false, true)]
    [InlineData(6, true, true, true)]
    [InlineData(7, false, false, false)]
    public async Task Output_equals_that_of_a_fresh_build(int seed, bool minify, bool hash, bool maps)
    {
        var options = new OutputOptions
        {
            IsOptimizing = minify,
            IsReloading = false,
            SourceMaps = maps ? SourceMapMode.Linked : SourceMapMode.None,
            EntryNames = hash ? "[name]-[hash]" : "[name]",
        };
        using var project = new RandomProject(seed);
        var directories = new DirectoryListingCache();
        var caches = (Build: new BuildCache(), Codegen: new CodegenCache(), Render: new RenderCache(), Pass: new PassContext());

        for (var step = 0; step <= Steps; step++)
        {
            var change = step == 0 ? "initial" : project.Change(directories);

            using var warm = await Traverse.From(project.Entry, [], [], directoryFiles: directories, buildCache: caches.Build,
                codegenCache: caches.Codegen, renderCache: caches.Render, passContext: caches.Pass, quiet: true);
            using var fresh = await Traverse.From(project.Entry, [], [], quiet: true);

            var expected = await Write(fresh, project.NewOutput(), options);
            var actual = await Write(warm, project.NewOutput(), options);

            Assert.Equal(expected.Keys.Order(), actual.Keys.Order());

            foreach (var (name, content) in expected)
            {
                Assert.True(content == actual[name], $"{name} is different after step {step} ({change}):\n{actual[name]}\ninstead of\n{content}");
            }
        }
    }

    private static async Task<IReadOnlyDictionary<string, string>> Write(Traverse graph, string target, OutputOptions options)
    {
        await new DiskResultWriter(graph.Context, target).WriteOut(options);
        return TestProject.ReadAll(target);
    }

    /// <summary>A page with two scripts that share modules, data, styles, and an image.</summary>
    private sealed class RandomProject : IDisposable
    {
        private readonly TestProject _project = new();
        private readonly Random _random;
        private readonly bool[] _exists = Enumerable.Range(0, Modules).Select(i => i < Modules - 3).ToArray();
        private int _version;
        private int _outputs;

        public RandomProject(int seed)
        {
            _random = new Random(seed);
            _project.Edit("package.json", seed % 2 == 0 ? """{"sideEffects":false}""" : "{}");
            _project.Edit("data.json", """{"v":0}""");
            _project.Edit("img.png", "PNG0");
            WriteStyle("page.css");
            WriteStyle("side.css");
            WritePage();
            WriteEntry("one");
            WriteEntry("two");

            for (var i = 0; i < Modules; i++)
            {
                if (_exists[i])
                {
                    WriteModule(i);
                }
            }
        }

        public string Entry => _project.PathOf("index.html");

        public string NewOutput() => Directory.CreateDirectory(Path.Combine(_project.Root, $"out{_outputs++}")).FullName;

        public void Dispose() => _project.Dispose();

        public string Change(DirectoryListingCache directories)
        {
            switch (_random.Next(9))
            {
                case 0 or 1 or 2:
                    var index = Pick();
                    WriteModule(index);
                    return $"edit of module {index}";
                case 3:
                    WriteEntry("two");
                    return "edit of a script";
                case 4:
                    _project.Edit("data.json", $$"""{"v":{{++_version}}}""");
                    return "edit of data";
                case 5:
                    _project.Edit("img.png", $"PNG{++_version}");
                    return "edit of an image";
                case 6:
                    WriteStyle(_random.Next(2) == 0 ? "page.css" : "side.css");
                    return "edit of a stylesheet";
                case 7 when Array.IndexOf(_exists, false) is >= 0 and var added:
                    _exists[added] = true;
                    WriteModule(added);
                    WriteEntry("one");
                    directories.Invalidate(_project.PathOf($"m{added}.js"));
                    return $"new module {added}";
                case 7:
                    WritePage();
                    return "edit of the page";
                default:
                    return "no change";
            }
        }

        private int Pick()
        {
            var existing = Enumerable.Range(0, Modules).Where(i => _exists[i]).ToArray();
            return existing[_random.Next(existing.Length)];
        }

        private void WriteStyle(string name)
            => _project.Edit(name, $".c{++_version} {{ color: red }} .i {{ background: url(./img.png) }}");

        private void WritePage()
            => _project.Edit("index.html", $"""<!doctype html><html><head><title>{++_version}</title><link rel="stylesheet" href="./page.css"></head><body><img src="./img.png"><script src="./one.js"></script><script src="./two.js"></script></body></html>""");

        private void WriteEntry(string name)
        {
            var used = Enumerable.Range(0, Modules).Where(i => _exists[i] && _random.Next(3) > 0).DefaultIfEmpty(0).ToList();
            _project.Edit($"{name}.js", string.Concat(used.Select(i => $"import {{ call{i} }} from './m{i}';\n"))
                + $"export const out = ['{name} {++_version}', {string.Join(", ", used.Select(i => $"call{i}()"))}].join();\n"
                + $"import('./m{used[^1]}').then(m => console.log(m.default));\n");
        }

        // Only imports modules with a higher number, so that there are no cycles.
        private void WriteModule(int index)
        {
            var text = new StringBuilder();
            var values = new List<string> { $"'{index} {++_version}'" };

            for (var i = index + 1; i < Modules; i++)
            {
                if (!_exists[i])
                {
                    continue;
                }

                switch (_random.Next(5))
                {
                    case 0:
                        text.AppendLine($"import * as all{i} from './m{i}';");
                        values.Add($"all{i}.call{i}()");
                        break;
                    case 1:
                        text.AppendLine($"import def{i}, {{ value{i} }} from './m{i}.js';");
                        values.Add($"def{i} + value{i}");
                        break;
                    case 2:
                        text.AppendLine($"export {{ value{i} as again{i} }} from './m{i}';");
                        break;
                }
            }

            if (_random.Next(3) == 0)
            {
                text.AppendLine("import data from './data.json';");
                values.Add("data.v");
            }

            if (_random.Next(4) == 0)
            {
                text.AppendLine("import image from './img.png';");
                values.Add("image");
            }

            if (_random.Next(5) == 0)
            {
                text.AppendLine("import './side.css';");
            }

            text.AppendLine($"export const value{index} = 'value {_version}';");
            text.AppendLine($"export function call{index}() {{ return [{string.Join(", ", values)}].join('|'); }}");
            text.AppendLine($"export default 'default {_version}';");
            _project.Edit($"m{index}.js", text.ToString());
        }
    }
}
