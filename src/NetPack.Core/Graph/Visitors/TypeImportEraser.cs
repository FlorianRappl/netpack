namespace NetPack.Graph.Visitors;

using System;
using System.Collections.Generic;
using System.Linq;
using NetPack.Syntax.Ast;
using AstNode = NetPack.Syntax.Ast.Node;

/// <summary>
/// Removes the imports of a TypeScript file that are only used for types. Usually that is
/// not visible at the import: <c>import { Props } from "./props"</c>. The parser drops all
/// types, i.e. what is imported but not mentioned anywhere has been used for one, or is not
/// used at all. TypeScript does not emit it in either case, thus the module does not run.
/// </summary>
internal sealed class TypeImportEraser : AstRewriter
{
    private readonly HashSet<string> _names;

    private TypeImportEraser(HashSet<string> names) => _names = names;

    /// <summary>
    /// Removes the unused imports. If the file contains JSX, <paramref name="jsxNames"/>
    /// are in use as well.
    /// </summary>
    public static void Erase(SourceFile ast, IEnumerable<string> jsxNames)
    {
        var imports = ast.Body.OfType<ImportDeclaration>().Where(m => m.Specifiers.Count > 0).ToList();

        if (imports.Count == 0)
        {
            return;
        }

        // Usually everything is found after a few statements, which ends the search.
        var eraser = new TypeImportEraser(imports.SelectMany(m => m.Specifiers).Select(m => m.Local.Name).ToHashSet(StringComparer.Ordinal));

        foreach (var statement in ast.Body)
        {
            if (eraser._names.Count == 0)
            {
                return;
            }

            if (statement is not ImportDeclaration)
            {
                eraser.Visit(statement);
            }
        }

        if (eraser.HasJsx)
        {
            eraser._names.ExceptWith(jsxNames);
        }

        foreach (var import in imports)
        {
            var used = import.Specifiers.Where(m => !eraser._names.Contains(m.Local.Name)).ToList();

            if (used.Count == 0)
            {
                ast.Body.Remove(import);
            }
            else if (used.Count < import.Specifiers.Count)
            {
                import.Specifiers = used;
            }
        }
    }

    private bool HasJsx { get; set; }

    protected override AstNode Dispatch(AstNode node)
    {
        switch (node)
        {
            case var _ when _names.Count == 0:
                return node;
            case Identifier identifier:
                // Might as well be the name of a property. Then an import stays for no reason.
                _names.Remove(identifier.Name);
                return node;
            case ExportNamedDeclaration { Source: null, Declaration: null } export:
                foreach (var specifier in export.Specifiers)
                {
                    _names.Remove(NameOf(specifier.Local));
                }

                return node;
        }

        return base.Dispatch(node);
    }

    protected override AstNode VisitJsxFragment(JsxFragment node)
    {
        HasJsx = true;
        return base.VisitJsxFragment(node);
    }

    protected override AstNode VisitJsxOpeningElement(JsxOpeningElement node)
    {
        HasJsx = true;
        MarkElement(node.Name);
        return base.VisitJsxOpeningElement(node);
    }

    private void MarkElement(AstNode name)
    {
        while (name is JsxMemberExpression member)
        {
            name = member.Object;
        }

        _names.Remove(NameOf(name));
    }

    private static string NameOf(AstNode node) => node switch
    {
        Identifier identifier => identifier.Name,
        JsxIdentifier identifier => identifier.Name,
        _ => "",
    };
}
