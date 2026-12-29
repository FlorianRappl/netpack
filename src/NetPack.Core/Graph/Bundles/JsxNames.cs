namespace NetPack.Graph.Bundles;

using NetPack.Syntax;
using Ast = NetPack.Syntax.Ast;

/// <summary>Provides what the name of a JSX element stands for.</summary>
internal static class JsxNames
{
    /// <summary>Creates the first argument of a factory, i.e. a variable or a text.</summary>
    public static Ast.Expression GetExpression(Ast.JsxName name)
    {
        // Only a lower case name (or that of a custom element) stands for itself.
        if (name is Ast.JsxMemberExpression
            || (name is Ast.JsxIdentifier { Name.Length: > 0 } ident && !char.IsAsciiLetterLower(ident.Name[0]) && !ident.Name.Contains('-')))
        {
            return GetReference(name);
        }

        var text = GetText(name);
        return new Ast.StringLiteral(text, text);
    }

    public static string GetText(Ast.JsxName name) => StackGuard.IsLow ? StackGuard.Continue(GetText, name) : name switch
    {
        Ast.JsxIdentifier id => id.Name,
        Ast.JsxMemberExpression m => $"{GetText(m.Object)}.{m.Property.Name}",
        Ast.JsxNamespacedName ns => $"{ns.Namespace.Name}:{ns.Name.Name}",
        _ => string.Empty,
    };

    private static Ast.Expression GetReference(Ast.JsxName name) => StackGuard.IsLow ? StackGuard.Continue(GetReference, name) : name switch
    {
        Ast.JsxMemberExpression member => new Ast.MemberExpression(GetReference(member.Object), new Ast.Identifier(member.Property.Name), false, false),
        Ast.JsxIdentifier { Name: "this" } => new Ast.ThisExpression(),
        _ => new Ast.Identifier(GetText(name)),
    };
}
