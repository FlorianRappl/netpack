namespace NetPack.Tests;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Graph.Writers;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using NetPack.Syntax.Printer;
using Xunit;

public class ReactRefreshTests
{
    private static string Instrument(string source, int moduleId = 7)
    {
        var module = Parser.ParseModule(source, "mod.js");
        var body = ReactRefresh.Instrument([.. module.Body], moduleId);
        return JsPrinter.Print(new SourceFile("mod.js", body, System.Array.Empty<Diagnostic>()));
    }

    [Fact]
    public void Registers_function_components()
    {
        var output = Instrument("function App() { return null; }");

        Assert.Contains("$RefreshReg$", output);
        Assert.Contains("$RefreshReg$(App", output);
        Assert.Contains("\"7 \"", output);           // family id is prefixed with the module id
        Assert.Contains("__netpackRefresh.register", output);
    }

    [Fact]
    public void Installs_a_refresh_boundary()
    {
        var output = Instrument("function App() { return null; }");

        Assert.Contains("module.hot.accept", output);
        Assert.Contains("isBoundary(exports)", output);
        Assert.Contains("__netpackRefresh.perform", output);
    }

    [Fact]
    public void Registers_arrow_and_hoc_components()
    {
        var arrow = Instrument("const Button = () => null;");
        Assert.Contains("$RefreshReg$(Button", arrow);

        var hoc = Instrument("const Card = memo(function () { return null; });");
        Assert.Contains("$RefreshReg$(Card", hoc);

        var forwardRef = Instrument("const Input = React.forwardRef(function () { return null; });");
        Assert.Contains("$RefreshReg$(Input", forwardRef);
    }

    [Fact]
    public void Leaves_non_component_modules_untouched()
    {
        var output = Instrument("function helper() { return 1; }\nconst value = 42;");

        Assert.DoesNotContain("$RefreshReg$", output);
        Assert.DoesNotContain("module.hot.accept", output);
    }

    [Fact]
    public void Lowercase_and_plain_values_are_not_components()
    {
        // Uppercase but not a function/HOC → not a component.
        var output = Instrument("const API_URL = \"https://example.com\";\nconst Config = { a: 1 };");
        Assert.DoesNotContain("$RefreshReg$", output);
    }

    [Fact]
    public void Setup_wires_the_runtime()
    {
        var body = ReactRefresh.BuildSetup(3);
        var output = JsPrinter.Print(new SourceFile("setup.js", body, System.Array.Empty<Diagnostic>()));

        Assert.Contains("__r(3)", output);                 // requires the runtime module
        Assert.Contains("injectIntoGlobalHook", output);
        Assert.Contains("globalThis.__netpackRefresh", output);
        Assert.Contains("performReactRefresh", output);
        Assert.Contains("isLikelyComponentType", output);
    }

    [Fact]
    public void Instrumented_output_reparses_cleanly()
    {
        var output = Instrument("export function App() { return null; }\nfunction App2() { return null; }");
        Assert.Empty(Parser.ParseModule(output, "out.js").Diagnostics);
    }

    // -- signatures --------------------------------------------------------

    private static string SignatureOf(string source, string name)
        => Regex.Match(Instrument(source), $@"\.sign\({name}, ""(\w+)"", function \(\) \{{\s*return (\[.*?\]);\s*\}}\)") is { Success: true } match
            ? $"{match.Groups[1].Value} {match.Groups[2].Value}"
            : "";

    [Fact]
    public void A_component_is_signed_by_its_hooks()
    {
        const string source = "function App() { const [a, setA] = useState(1); useEffect(() => { run(a); }); return a; }";
        var signature = SignatureOf(source, "App");

        Assert.NotEqual("", signature);
        // What it renders or does within a hook has no influence on the state, ...
        Assert.Equal(signature, SignatureOf(source.Replace("return a", "return [a, 'text']").Replace("run(a)", "other(a)"), "App"));
        // ... while each of these does.
        Assert.NotEqual(signature, SignatureOf(source.Replace("useState(1)", "useState(2)"), "App"));
        Assert.NotEqual(signature, SignatureOf(source.Replace("[a, setA]", "[b, setA]"), "App"));
        Assert.NotEqual(signature, SignatureOf(source.Replace("return a", "useRef(); return a"), "App"));
        Assert.NotEqual(signature, SignatureOf(source.Replace("useEffect", "useLayoutEffect"), "App"));
    }

    [Fact]
    public void A_component_depends_on_the_custom_hooks_it_uses()
    {
        Assert.EndsWith("[useName, React.useThing]", SignatureOf("function App() { useName(); React.useState(); React.useThing(); }", "App"));
        Assert.EndsWith("[]", SignatureOf("const App = memo(function () { useState(); });", "App"));
        Assert.Equal("", SignatureOf("function App() { const f = () => useState(); return null; }", "App")); // not its own
        Assert.Equal("", SignatureOf("function App() { return user(); }", "App"));
    }

    [Fact]
    public void A_custom_hook_is_signed_but_is_no_boundary()
    {
        var output = Instrument("function useName() { const [x] = useState('joe'); return x; }");

        Assert.Contains(".sign(useName", output);
        Assert.DoesNotContain("module.hot.accept", output);
        Assert.DoesNotContain("$RefreshReg$", output);
        Assert.Empty(Parser.ParseModule(output, "out.js").Diagnostics);
    }

    // -- bundles -----------------------------------------------------------

    private static async Task<IReadOnlyDictionary<string, string>> Serve(string entry)
    {
        using var project = new TestProject(
            ("index.html", """<!doctype html><html><head><title>x</title></head><body><script src="./one.jsx"></script><script src="./two.jsx"></script></body></html>"""),
            ("one.jsx", "import { App } from './app.jsx'; import('./lazy.jsx'); console.log('one', <App />);"),
            ("two.jsx", "import { App } from './app.jsx'; console.log('two', <App />);"),
            ("app.jsx", "import React, { useState } from 'react'; export function App() { useState(1); return <b />; }"),
            ("lazy.jsx", "import React from 'react'; export function Lazy() { return <i />; }"),
            ("node_modules/react/index.js", "exports.createElement = function () {}; exports.useState = function () {};"),
            ("node_modules/react-refresh/package.json", """{"name":"react-refresh","version":"1.0.0"}"""),
            ("node_modules/react-refresh/runtime.js", "exports.injectIntoGlobalHook = function () { return 'the runtime'; };"));
        using var graph = await Traverse.From(project.PathOf(entry), [], [], devServer: true);
        var target = Path.Combine(project.Root, "out");
        Directory.CreateDirectory(target);
        await new DiskResultWriter(graph.Context, target).WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = true });
        return TestProject.ReadAll(target);
    }

    [Fact]
    public async Task The_scripts_of_a_page_set_up_the_runtime()
    {
        var files = await Serve("index.html");

        Assert.All(files.Where(m => m.Key.EndsWith(".js")), m => Assert.Empty(Parser.ParseModule(m.Value, m.Key).Diagnostics));
        Assert.Single(files.Values, m => m.Contains("\"the runtime\""));
        // Either of them may be the first to run. The chunk comes too late in any case.
        Assert.Contains("injectIntoGlobalHook(", files["one.js"]);
        Assert.Contains("injectIntoGlobalHook(", files["two.js"]);
        Assert.DoesNotContain("injectIntoGlobalHook(", files["lazy.js"]);
        Assert.Contains("$RefreshReg$(Lazy", files["lazy.js"]);
        Assert.Single(files.Values, m => m.Contains("$RefreshReg$(App"));
    }

    [Fact]
    public async Task A_script_as_entry_point_sets_up_the_runtime()
        => Assert.Contains("injectIntoGlobalHook(", (await Serve("two.jsx"))["two.js"]);
}
