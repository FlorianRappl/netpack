namespace NetPack.Graph.Bundles;

using System.Collections.Generic;
using NetPack.Syntax;
using NetPack.Syntax.Ast;

/// <summary>
/// Replaces the uses of imported variables by a look-up in the module they come from
/// (<c>count</c> → <c>__i0.count</c>), so that they always have the current value. Names
/// that are declared again in an inner scope are left alone there.
/// </summary>
/// <param name="targets">Maps each imported variable to the module object and the name of
/// the export within it.</param>
internal sealed class ImportFollower(IReadOnlyDictionary<string, (string Module, string Name)> targets) : VariableRewriter
{
    public void Rewrite(List<Statement> body)
    {
        for (var i = 0; i < body.Count; i++)
        {
            body[i] = St(body[i]);
        }
    }

    protected override bool IsOfInterest(string name) => targets.ContainsKey(name);

    protected override Expression? Replace(Identifier variable)
    {
        if (!targets.TryGetValue(variable.Name, out var target))
        {
            return null;
        }

        var isPlain = CharUtil.IsIdentifierName(target.Name);
        Expression key = isPlain ? new Identifier(target.Name) : new StringLiteral(target.Name, target.Name);
        return new MemberExpression(new Identifier(target.Module), key, computed: !isPlain, optional: false);
    }

    // -- calls ----------------------------------------------------------------------

    // `count()` must not turn into a method call, which would pass the module as `this`.
    private Expression Detach(Expression original, Expression rewritten)
        => original is Identifier && !ReferenceEquals(original, rewritten)
            ? new ParenthesizedExpression(new SequenceExpression([new NumericLiteral("0"), rewritten]))
            : rewritten;

    protected override Node VisitCallExpression(CallExpression node)
    {
        node.Callee = Detach(node.Callee, Ex(node.Callee));
        RewriteList(node.Arguments);
        return node;
    }

    protected override Node VisitTaggedTemplateExpression(TaggedTemplateExpression node)
    {
        node.Tag = Detach(node.Tag, Ex(node.Tag));
        node.Quasi = Ch(node.Quasi);
        return node;
    }
}
