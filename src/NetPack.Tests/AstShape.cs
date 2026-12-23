namespace NetPack.Tests;

using System.Collections;
using System.Linq;
using System.Reflection;
using System.Text;
using NetPack.Syntax.Ast;

/// <summary>Writes down a tree without what does not matter: positions, how a literal was
/// spelled, and parentheses.</summary>
internal static class AstShape
{
    public static string Describe(Node node)
    {
        var text = new StringBuilder();
        Append(text, node);
        return text.ToString();
    }

    private static void Append(StringBuilder text, object? value)
    {
        switch (value)
        {
            case null:
                text.Append('-');
                break;
            case ParenthesizedExpression parentheses:
                Append(text, parentheses.Expression);
                break;
            case string or bool or System.Enum:
                text.Append(value);
                break;
            case IEnumerable items:
                text.Append('[');

                foreach (var item in items)
                {
                    Append(text, item);
                    text.Append(',');
                }

                text.Append(']');
                break;
            case Node node:
                text.Append(node.GetType().Name).Append('(');

                foreach (var property in node.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                    .Where(m => m.GetIndexParameters().Length == 0 && m.Name is not ("Start" or "End" or "Kind" or "Raw" or "Diagnostics" or "Source" or "FileName") || (m.Name == "Source" && node is not SourceFile))
                    .OrderBy(m => m.Name, System.StringComparer.Ordinal))
                {
                    text.Append(property.Name).Append('=');
                    Append(text, property.GetValue(node));
                    text.Append(';');
                }

                text.Append(')');
                break;
            default:
                text.Append(value);
                break;
        }
    }
}
