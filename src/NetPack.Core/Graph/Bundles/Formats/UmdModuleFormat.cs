namespace NetPack.Graph.Bundles;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Ast = NetPack.Syntax.Ast;

/// <summary>
/// Universal Module Definition output: the whole bundle is wrapped in the classic
/// UMD IIFE that adapts to CommonJS, AMD, or a browser global. Externals and
/// sibling bundles become factory parameters (resolved via <c>require</c>,
/// <c>define([…])</c> or <c>root[…]</c>), and the entry is returned from the
/// factory. The browser-global names are derived from the names of the files and
/// specifiers, unless they are given (see <see cref="OutputOptions.GlobalName"/> and
/// <see cref="OutputOptions.Globals"/>).
/// </summary>
sealed class UmdModuleFormat : JsModuleFormat
{
    private const string BaseUrl = "__nurl";
    private const string Load = "__load";

    private readonly List<(string Specifier, string Url, string[] Global, string Local)> _deps = [];
    private bool _needsBaseUrl;
    private bool _needsLoad;
    private bool _loadsNested;

    /// <summary>The name for the exports of the entry point, if there is one.</summary>
    public string ConfiguredName { get; init; } = "";

    /// <summary>The names for the externals, as far as they are known.</summary>
    public IReadOnlyDictionary<string, string>? Globals { get; init; }

    public override bool HasRawExternals => true;

    public override Ast.Statement ImportSharedBundle(Ast.Identifier local, Bundle bundle)
    {
        // The binding is provided directly by the matching factory parameter. A chunk
        // announces itself like any other bundle, i.e. under the name of its file.
        _deps.Add((RequireRef(bundle.GetFileName()), Ref(bundle.GetFileName()), GetGlobal(bundle), local.Name));
        return new Ast.EmptyStatement();
    }

    public override Ast.Statement ImportExternal(Ast.Identifier local, string specifier, IReadOnlyList<Ast.ImportAttribute> attributes)
    {
        // Whatever is not known has to be available under its specifier.
        _deps.Add((specifier, specifier, Globals?.GetValueOrDefault(specifier) is { } name ? GlobalVariable.Split(name) : [specifier], local.Name));
        return new Ast.EmptyStatement();
    }

    public override IReadOnlyList<Ast.Statement> ExportRegistry(Ast.Identifier registry)
        => new List<Ast.Statement> { new Ast.ReturnStatement(registry) };

    public override IReadOnlyList<Ast.Statement> ExportRoot(Ast.Expression rootRequire, RootExports exports)
        => new List<Ast.Statement> { new Ast.ReturnStatement(rootRequire) };

    public override Ast.Expression? ImportMeta(string? property)
    {
        switch (property)
        {
            case null:
                return new Ast.ObjectExpression([new Ast.Property(new Ast.Identifier("url"), ImportMeta("url"), Ast.PropertyKind.Init, false, false, false)]);
            case "url":
                _needsBaseUrl = true;
                return new Ast.Identifier(BaseUrl);
            default:
                return null;
        }
    }

    /// <summary>A chunk is in the same format, so what it exports arrives where the module
    /// system at hand puts it. A mere <c>import()</c> would only run it.</summary>
    public override Ast.Expression DynamicImport(Bundle bundle, Func<Ast.Expression, Ast.Expression>? convert)
    {
        _needsLoad = true;
        var fileName = bundle.GetFileName();
        var global = GetGlobal(bundle);
        _loadsNested |= global.Length > 1;
        var chunk = new Ast.CallExpression(new Ast.Identifier(Load), [MakeString(RequireRef(fileName)), AutoReference(fileName), MakeString(string.Join('.', global))], false);
        return convert is null ? chunk : Then(chunk, convert);
    }

    public override Ast.Expression AutoReference(string fileName)
    {
        _needsBaseUrl = true;
        var url = new Ast.NewExpression(new Ast.Identifier("URL"),
            new List<Ast.Expression> { MakeString(Ref(fileName)), new Ast.Identifier(BaseUrl) });
        return new Ast.MemberExpression(url, new Ast.Identifier("href"), false, false);
    }

    public override Ast.SourceFile Wrap(Ast.SourceFile module)
    {
        var requireDeps = string.Join(", ", _deps.Select(d => $"require({Quote(d.Specifier)})"));
        var depNames = string.Join(", ", _deps.Select(d => Quote(d.Url)));
        var rootDeps = string.Join(", ", _deps.Select(d => Access("root", d.Global)));
        var parameters = string.Join(", ", _deps.Select(d => d.Local));
        var global = Bundle is not null ? GetGlobal(Bundle) : [GlobalName("")];
        // `Acme` may already exist, e.g. as there is another library within it.
        var parents = string.Concat(Enumerable.Range(1, global.Length - 1).Select(m => Access("root", global[..m])).Select(m => $"{m} = {m} || {{}}; "));

        var template =
            "(function (root, factory) {\n" +
            "  if (typeof exports === \"object\" && typeof module !== \"undefined\") { module.exports = factory(" + requireDeps + "); }\n" +
            "  else if (typeof define === \"function\" && define.amd) { define([" + depNames + "], factory); }\n" +
            "  else { " + parents + Access("root", global) + " = factory(" + rootDeps + "); }\n" +
            "})(typeof self !== \"undefined\" ? self : this, function (" + parameters + ") { \"__NETPACK_BODY__\"; });\n";

        var body = new List<Ast.Statement>();

        if (_needsLoad)
        {
            const string root = "(typeof self !== \"undefined\" ? self : globalThis)";
            var value = _loadsNested ? $"name.split(\".\").reduce((value, key) => value[key], {root})" : $"{root}[name]";
            body.AddRange(FormatSupport.Parse(
                $$"""
                function {{Load}}(file, url, name) {
                  if (typeof exports === "object" && typeof module !== "undefined") return Promise.resolve().then(() => require(file));
                  if (typeof define === "function" && define.amd) return new Promise((resolve, reject) => require([url], resolve, reject));
                  return import(url).then(() => {{value}});
                }
                """));
        }

        if (_needsBaseUrl)
        {
            // Resolve the running bundle's own URL so module-relative references
            // (assets, chunks) work wherever it is loaded from:
            //   1. the browser's <script> element (document.currentScript.src),
            //   2. Node's __filename (CommonJS),
            //   3. otherwise, recover it from a thrown error's stack trace — this
            //      covers browser workers, injected/inline scripts, and other cases
            //      where currentScript is null and __filename is undefined.
            const string fallback =
                """
                (function () {
                  try {
                    throw new Error();
                  } catch (t) {
                    const e = ("" + t.stack).match(/(https?|file|ftp|chrome-extension|moz-extension):\/\/[^)\n]+/g);

                    if (e) {
                      return e[0].replace(/^((?:https?|file|ftp|chrome-extension|moz-extension):\/\/.+)\/[^\/]+$/, "$1") + "/";
                    }
                  }

                  return typeof location !== "undefined" ? location.href : "file:///";
                })()
                """;

            body.AddRange(FormatSupport.Parse(
                $"const {BaseUrl} = typeof document !== \"undefined\" && document.currentScript ? document.currentScript.src : (typeof __filename !== \"undefined\" ? \"file://\" + __filename.replace(/[%?#]/g, encodeURIComponent) : {fallback});"));
        }

        body.AddRange(module.Body);
        return FormatSupport.Inject(template, body);
    }

    private static string Quote(string value) => CssModules.JsString(value);

    private static string Access(string root, IEnumerable<string> path) => root + string.Concat(path.Select(m => $"[{Quote(m)}]"));

    /// <summary>The path to the global variable that has the exports of a bundle. Only the
    /// entry point is known to others, everything else is called like its file.</summary>
    private string[] GetGlobal(Bundle bundle)
        => bundle.IsPrimary && ConfiguredName.Length > 0 ? GlobalVariable.Split(ConfiguredName) : [GlobalName(bundle.BaseName)];

    private static string GlobalName(string name)
    {
        var sb = new StringBuilder();

        foreach (var c in name)
        {
            sb.Append(char.IsLetterOrDigit(c) || c is '_' or '$' ? c : '_');
        }

        var result = sb.ToString();
        return result.Length == 0 || char.IsDigit(result[0]) ? "_" + result : result;
    }
}
