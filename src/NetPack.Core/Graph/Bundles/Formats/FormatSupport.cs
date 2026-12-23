namespace NetPack.Graph.Bundles;

using System.Collections.Generic;
using NetPack.Syntax;
using Ast = NetPack.Syntax.Ast;

/// <summary>
/// Shared helpers for the non-ESM <see cref="JsModuleFormat"/> implementations:
/// parsing runtime snippets to AST, and splicing the assembled bundle body into a
/// parsed envelope template.
/// </summary>
static class FormatSupport
{
    private static readonly ParserOptions Options = new() { Tolerant = true, TypeScript = false, Jsx = false };

    /// <summary>Parses a snippet of ordinary JavaScript into its statements.</summary>
    public static List<Ast.Statement> Parse(string source)
        => new(Parser.ParseModule(source, "netpack:format", Options).Body);

    /// <summary>
    /// Parses an envelope <paramref name="template"/> and replaces the body of the
    /// block flagged with a leading <c>"__NETPACK_BODY__";</c> marker with
    /// <paramref name="body"/> — used to wrap the bundle in a UMD IIFE or a
    /// SystemJS <c>System.register</c> factory.
    /// </summary>
    public static Ast.SourceFile Inject(string template, IList<Ast.Statement> body)
    {
        var parsed = Parser.ParseModule(template, "netpack:envelope", Options);
        new BodyInjector(body).Visit(parsed);
        return parsed;
    }

    private sealed class BodyInjector(IList<Ast.Statement> body) : Ast.AstRewriter
    {
        protected override Ast.Node VisitBlockStatement(Ast.BlockStatement node)
        {
            if (node.Body.Count > 0
                && node.Body[0] is Ast.ExpressionStatement { Expression: Ast.StringLiteral { Value: "__NETPACK_BODY__" } })
            {
                node.Body.Clear();

                foreach (var statement in body)
                {
                    node.Body.Add(statement);
                }

                return node;
            }

            return base.VisitBlockStatement(node);
        }
    }
}
