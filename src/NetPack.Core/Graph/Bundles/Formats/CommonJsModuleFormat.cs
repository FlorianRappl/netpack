namespace NetPack.Graph.Bundles;

using System;
using System.Collections.Generic;
using NetPack.Syntax;
using Ast = NetPack.Syntax.Ast;

/// <summary>
/// CommonJS output: sibling bundles and externals are loaded with
/// <c>require(…)</c>, the bundle is exposed through <c>module.exports</c>, and
/// module-relative references resolve against a <c>__filename</c>-derived base URL.
/// Targets Node. Chunks are CommonJS as well, so they are also loaded with
/// <c>require(…)</c> on demand; a native <c>import()</c> would only give access to
/// <c>module.exports</c> as a whole. For anything else it is used (supported in Node CJS).
/// </summary>
sealed class CommonJsModuleFormat : JsModuleFormat
{
    private const string BaseUrl = "__nurl";
    private const string Load = "__load";

    private bool _needsBaseUrl;
    private bool _needsLoad;

    public override bool HasRawExternals => true;

    public override Ast.Statement ImportSharedBundle(Ast.Identifier local, Bundle bundle)
        => Bind(local, Require(RequireRef(bundle.GetFileName())));

    public override Ast.Statement ImportExternal(Ast.Identifier local, string specifier, IReadOnlyList<Ast.ImportAttribute> attributes)
        => Bind(local, Require(specifier));

    public override IReadOnlyList<Ast.Statement> ExportRegistry(Ast.Identifier registry)
        => [ModuleExports(registry)];

    public override IReadOnlyList<Ast.Statement> ExportRoot(Ast.Expression rootRequire, RootExports exports)
        => [ModuleExports(rootRequire)];

    public override Ast.Expression AutoReference(string fileName)
    {
        _needsBaseUrl = true;
        var url = new Ast.NewExpression(new Ast.Identifier("URL"),
            new List<Ast.Expression> { MakeString(Ref(fileName)), new Ast.Identifier(BaseUrl) });
        return new Ast.MemberExpression(url, new Ast.Identifier("href"), false, false);
    }

    public override Ast.Expression? ImportMeta(string? property)
    {
        switch (property)
        {
            case null:
                return new Ast.ObjectExpression([new Ast.Property(new Ast.Identifier("url"), ImportMeta("url"), Ast.PropertyKind.Init, false, false, false)]);
            case "url":
                _needsBaseUrl = true;
                return new Ast.Identifier(BaseUrl);
            case "dirname" or "filename":
                return new Ast.Identifier($"__{property}");
            default:
                return null;
        }
    }

    public override Ast.Expression DynamicImport(Bundle bundle, Func<Ast.Expression, Ast.Expression>? convert)
    {
        _needsLoad = true;
        var chunk = new Ast.CallExpression(new Ast.Identifier(Load), [MakeString(RequireRef(bundle.GetFileName()))], false);
        return convert is null ? chunk : Then(chunk, convert);
    }

    public override Ast.SourceFile Wrap(Ast.SourceFile module)
    {
        if (!_needsLoad && !_needsBaseUrl)
        {
            return module;
        }

        var body = new List<Ast.Statement>();

        if (_needsLoad)
        {
            // Within the modules, `require` is something else.
            body.AddRange(FormatSupport.Parse(
                $"const {Load} = (file) => Promise.resolve().then(() => require(file));"));
        }

        if (_needsBaseUrl)
        {
            body.AddRange(FormatSupport.Parse(
                $"const {BaseUrl} = require(\"url\").pathToFileURL(__filename).href;"));
        }

        body.AddRange(module.Body);
        return new Ast.SourceFile(module.FileName, body, module.Diagnostics);
    }

    private static Ast.CallExpression Require(string specifier)
        => new(new Ast.Identifier("require"), new List<Ast.Expression> { MakeString(specifier) }, false);

    private static Ast.VariableStatement Bind(Ast.Identifier local, Ast.Expression value)
        => new(Ast.VariableKind.Const, [new Ast.VariableDeclarator(local, value)]);

    private static Ast.Statement ModuleExports(Ast.Expression value)
    {
        var target = new Ast.MemberExpression(new Ast.Identifier("module"), new Ast.Identifier("exports"), false, false);
        return new Ast.ExpressionStatement(new Ast.AssignmentExpression(TokenKind.Equals, target, value));
    }
}
