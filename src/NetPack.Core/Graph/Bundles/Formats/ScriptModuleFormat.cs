namespace NetPack.Graph.Bundles;

using System.Collections.Generic;
using Ast = NetPack.Syntax.Ast;

/// <summary>
/// A plain script in the sense of the web, for what is started without
/// <c>type="module"</c>: workers and service workers. It can neither import nor export
/// anything, which is why it is only used for a bundle that contains all it needs.
/// </summary>
sealed class ScriptModuleFormat : JsModuleFormat
{
    private const string BaseUrl = "__nurl";

    private bool _needsBaseUrl;

    /// <summary>Not reached, as such a bundle does not share anything.</summary>
    public override Ast.Statement ImportSharedBundle(Ast.Identifier local, Bundle bundle)
        => throw new System.NotSupportedException("A script cannot use a shared bundle.");

    /// <summary>Not reached, as externals require an ES module.</summary>
    public override Ast.Statement ImportExternal(Ast.Identifier local, string specifier, IReadOnlyList<Ast.ImportAttribute> attributes)
        => throw new System.NotSupportedException($"A script cannot import '{specifier}'.");

    public override IReadOnlyList<Ast.Statement> ExportRegistry(Ast.Identifier registry) => [];

    public override IReadOnlyList<Ast.Statement> ExportRoot(Ast.Expression rootRequire, RootExports exports)
        => [new Ast.ExpressionStatement(rootRequire)];

    public override Ast.Expression AutoReference(string fileName)
    {
        _needsBaseUrl = true;
        var url = new Ast.NewExpression(new Ast.Identifier("URL"), new List<Ast.Expression> { MakeString(Ref(fileName)), new Ast.Identifier(BaseUrl) });
        return new Ast.MemberExpression(url, new Ast.Identifier("href"), false, false);
    }

    public override Ast.Expression? ImportMeta(string? property)
    {
        switch (property)
        {
            case null:
                return new Ast.ObjectExpression([new Ast.Property(new Ast.Identifier("url"), ImportMeta("url")!, Ast.PropertyKind.Init, false, false, false)]);
            case "url":
                _needsBaseUrl = true;
                return new Ast.Identifier(BaseUrl);
            default:
                // Whatever it is, the mere syntax would be an error.
                return new Ast.UnaryExpression(Syntax.TokenKind.VoidKeyword, new Ast.NumericLiteral("0"));
        }
    }

    public override Ast.SourceFile Wrap(Ast.SourceFile module)
    {
        var body = new List<Ast.Statement>();

        if (_needsBaseUrl)
        {
            // The location of a worker is that of its script.
            body.AddRange(FormatSupport.Parse(
                $"const {BaseUrl} = typeof document !== \"undefined\" && document.currentScript ? document.currentScript.src : location.href;"));
        }

        body.AddRange(module.Body);
        return FormatSupport.Inject("(function () { \"__NETPACK_BODY__\"; })();\n", body);
    }
}
