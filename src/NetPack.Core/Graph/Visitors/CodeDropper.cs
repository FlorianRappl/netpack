namespace NetPack.Graph.Visitors;

using System;
using System.Collections.Generic;
using System.Linq;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using AstNode = NetPack.Syntax.Ast.Node;

/// <summary>
/// Removes what only is of use during development, see <see cref="DropKinds"/>. A call that
/// is a part of something else becomes <c>undefined</c>, which is what it returns.
///
/// This runs before the dependencies of a module are collected, so what is only required
/// for something to be logged does not become a part of the build.
/// </summary>
internal sealed class CodeDropper : VariableRewriter
{
    private const string Console = "console";

    private readonly DropKinds _kinds;

    private CodeDropper(DropKinds kinds) => _kinds = kinds;

    /// <summary>Removes what is not wanted from the module with the given content.</summary>
    public static void Drop(SourceFile ast, string content, DropKinds kinds)
    {
        // Most modules have neither.
        if (kinds.HasFlag(DropKinds.Console) && !content.Contains(Console, StringComparison.Ordinal))
        {
            kinds &= ~DropKinds.Console;
        }

        if (kinds.HasFlag(DropKinds.Debugger) && !content.Contains("debugger", StringComparison.Ordinal))
        {
            kinds &= ~DropKinds.Debugger;
        }

        if (kinds != DropKinds.None)
        {
            var dropper = new CodeDropper(kinds);
            dropper.Enter(GetTopLevelNames(ast));
            dropper.Visit((AstNode)ast);
        }
    }

    private static List<string> GetTopLevelNames(SourceFile ast)
    {
        var statements = ast.Body.Select(m => m switch
        {
            ExportNamedDeclaration { Declaration: Statement declaration } => declaration,
            ExportDefaultDeclaration { Declaration: Statement declaration } => declaration,
            _ => m,
        }).ToList();
        var names = LexicalNames(statements) ?? [];
        names.AddRange(ast.Body.OfType<ImportDeclaration>().SelectMany(m => m.Specifiers).Select(m => m.Local.Name));
        VarCollector.Collect(ast.Body, names);
        return names;
    }

    protected override bool IsOfInterest(string name) => name == Console;

    protected override Expression? Replace(Identifier variable) => null;

    protected override AstNode Dispatch(AstNode node)
        => node is DebuggerStatement && _kinds.HasFlag(DropKinds.Debugger) ? Nothing(node) : base.Dispatch(node);

    protected override AstNode VisitExpressionStatement(ExpressionStatement node)
        => IsLogging(node.Expression) ? Nothing(node) : base.VisitExpressionStatement(node);

    protected override AstNode VisitCallExpression(CallExpression node)
        => IsLogging(node)
            ? new UnaryExpression(TokenKind.VoidKeyword, new NumericLiteral("0")) { Start = node.Start, End = node.End }
            : base.VisitCallExpression(node);

    private static EmptyStatement Nothing(AstNode node) => new() { Start = node.Start, End = node.End };

    /// <summary>Recognizes <c>console.log()</c>, and also <c>console.log.call(console)</c>.</summary>
    private bool IsLogging(Expression node)
    {
        if (!_kinds.HasFlag(DropKinds.Console) || Unwrap(node) is not CallExpression call || Unwrap(call.Callee) is not MemberExpression member)
        {
            return false;
        }

        // `const log = console.log.bind(console)` does not log anything yet, and someone
        // is going to call the result.
        if (member is { Computed: false, Property: Identifier { Name: "bind" } } && Unwrap(member.Object) is MemberExpression)
        {
            return false;
        }

        Expression current = member;

        while (current is MemberExpression next)
        {
            current = Unwrap(next.Object);
        }

        return current is Identifier { Name: Console } && !IsDeclared(Console);
    }

    private static Expression Unwrap(Expression node)
    {
        while (node is ParenthesizedExpression group)
        {
            node = group.Expression;
        }

        return node;
    }
}
