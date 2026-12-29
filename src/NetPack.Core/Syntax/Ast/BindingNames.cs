namespace NetPack.Syntax.Ast;

using System.Collections.Generic;

/// <summary>
/// Lists the variables that a binding target introduces, which is a plain name or an
/// arbitrarily nested destructuring pattern.
/// </summary>
internal static class BindingNames
{
    public static void Collect(Node? target, ICollection<string> names)
    {
        if (StackGuard.IsLow)
        {
            StackGuard.Continue(static m => Collect(m.target, m.names), (target, names));
            return;
        }

        switch (target)
        {
            case Identifier id:
                names.Add(id.Name);
                break;
            case AssignmentExpression assignment: // a default: `[a = 1]`
                Collect(assignment.Left, names);
                break;
            case SpreadElement spread:
                Collect(spread.Argument, names);
                break;
            case ArrayExpression array:
                foreach (var element in array.Elements)
                {
                    Collect(element, names);
                }
                break;
            case ObjectExpression obj:
                foreach (var member in obj.Properties)
                {
                    // The value of a shorthand is its default (`{ a = 1 }`), if any.
                    Collect(member is Property property ? (property.Shorthand ? property.Key : property.Value) : member, names);
                }
                break;
        }
    }
}
