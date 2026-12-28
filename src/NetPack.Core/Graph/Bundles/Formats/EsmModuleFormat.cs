namespace NetPack.Graph.Bundles;

using System.Collections.Generic;
using NetPack.Syntax;
using Ast = NetPack.Syntax.Ast;

/// <summary>
/// The native ECMAScript module format: real <c>import</c> / <c>export</c>
/// statements, dynamic <c>import()</c>, and <c>import.meta.url</c>-relative
/// references for chunks and assets. This is netpack's default and needs no outer
/// envelope.
/// </summary>
sealed class EsmModuleFormat : JsModuleFormat
{
    public override bool IsStrict => true;

    public override bool CanAwait => true;

    public override Ast.Statement ImportSharedBundle(Ast.Identifier local, Bundle bundle)
        => new Ast.ImportDeclaration([new Ast.ImportDefaultSpecifier(local)], MakeString(Ref(bundle.GetFileName())), false);

    public override Ast.Statement ImportExternal(Ast.Identifier local, string specifier, IReadOnlyList<Ast.ImportAttribute> attributes)
        => new Ast.ImportDeclaration([new Ast.ImportNamespaceSpecifier(local)], MakeString(specifier), false) { Attributes = attributes };

    public override IReadOnlyList<Ast.Statement> ExportRegistry(Ast.Identifier registry)
        => [new Ast.ExportDefaultDeclaration(registry)];

    /// <summary>
    /// Writes <c>const { a: __e0 } = __r(0); export { __e0 as a };</c>. The exports do not
    /// keep their name in between, as that could be a reserved word (<c>export { x as
    /// delete }</c>) or hide a global from all of the modules in the bundle
    /// (<c>export { fetch }</c>).
    /// </summary>
    public override IReadOnlyList<Ast.Statement> ExportRoot(Ast.Expression rootRequire, RootExports exports)
    {
        if (!exports.IsEsModule)
        {
            return [new Ast.ExportDefaultDeclaration(rootRequire)];
        }

        var trailer = new List<Ast.Statement>();

        if (exports.Names.Count == 0)
        {
            trailer.Add(new Ast.ExpressionStatement(rootRequire));
        }
        else
        {
            var properties = new List<Ast.Node>();
            var specifiers = new List<Ast.ExportSpecifier>();

            foreach (var name in exports.Names)
            {
                var local = $"__e{specifiers.Count}";
                properties.Add(new Ast.Property(NameNode(name), new Ast.Identifier(local), Ast.PropertyKind.Init, false, false, false));
                specifiers.Add(new Ast.ExportSpecifier(new Ast.Identifier(local), NameNode(name), false));
            }

            trailer.Add(new Ast.VariableStatement(Ast.VariableKind.Const, [new Ast.VariableDeclarator(new Ast.ObjectExpression(properties), rootRequire)]));
            trailer.Add(new Ast.ExportNamedDeclaration(null, specifiers, null, false));
        }

        foreach (var specifier in exports.Provided)
        {
            trailer.Add(new Ast.ExportAllDeclaration(MakeString(specifier), null));
        }

        return trailer;
    }

    private static Ast.Expression NameNode(string name)
        => CharUtil.IsIdentifierName(name) ? new Ast.Identifier(name) : MakeString(name);

    public override Ast.Expression AutoReference(string fileName)
    {
        var importMeta = new Ast.MemberExpression(new Ast.Identifier("import"), new Ast.Identifier("meta"), false, false);
        var importMetaUrl = new Ast.MemberExpression(importMeta, new Ast.Identifier("url"), false, false);
        // Not `URL.parse`, which browsers only know since 2024.
        var url = new Ast.NewExpression(new Ast.Identifier("URL"), new List<Ast.Expression> { MakeString(Ref(fileName)), importMetaUrl });
        return new Ast.MemberExpression(url, new Ast.Identifier("href"), false, false);
    }
}
