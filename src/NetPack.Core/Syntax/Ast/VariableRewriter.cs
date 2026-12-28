namespace NetPack.Syntax.Ast;

using System;
using System.Collections.Generic;

/// <summary>
/// Replaces variables where they are used. Names that are declared again in an inner scope
/// are left alone there, and so is everything that only looks like a variable, e.g. the
/// name of a property.
/// </summary>
internal abstract class VariableRewriter : AstRewriter
{
    // Only holds the scopes that declare one of the names, which hardly ever happens.
    private readonly List<HashSet<string>> _scopes = [];

    /// <summary>Tells whether the declarations of this name matter.</summary>
    protected abstract bool IsOfInterest(string name);

    /// <summary>Provides what to use in place of a variable, if anything.</summary>
    protected abstract Expression? Replace(Identifier variable);

    protected override Node Dispatch(Node node)
        => node is Identifier id ? (Look(id) ?? node) : base.Dispatch(node);

    private Expression? Look(Identifier id) => IsDeclared(id.Name) ? null : Replace(id);

    /// <summary>Tells whether one of the scopes we are in has a variable with that name.</summary>
    protected bool IsDeclared(string name)
    {
        foreach (var scope in _scopes)
        {
            if (scope.Contains(name))
            {
                return true;
            }
        }

        return false;
    }

    // -- scopes ----------------------------------------------------------------

    protected bool Enter(List<string>? names)
    {
        var scope = default(HashSet<string>);

        foreach (var name in names ?? [])
        {
            if (IsOfInterest(name))
            {
                (scope ??= new(StringComparer.Ordinal)).Add(name);
            }
        }

        if (scope is null)
        {
            return false;
        }

        _scopes.Add(scope);
        return true;
    }

    protected void Leave(bool entered)
    {
        if (entered)
        {
            _scopes.RemoveAt(_scopes.Count - 1);
        }
    }

    private bool EnterFunction(string? ownName, IList<Parameter> parameters, Node body)
    {
        var names = new List<string>();

        if (ownName is not null)
        {
            names.Add(ownName);
        }

        foreach (var parameter in parameters)
        {
            BindingNames.Collect(parameter.Pattern, names);
        }

        if (body is BlockStatement block)
        {
            // `var` belongs to the function, no matter how deep it is declared.
            VarCollector.Collect(block.Body, names);
        }

        return Enter(names);
    }

    protected static List<string>? LexicalNames(IList<Statement> body)
    {
        var names = default(List<string>);

        foreach (var statement in body)
        {
            switch (statement)
            {
                case VariableStatement variable:
                    foreach (var declarator in variable.Declarations)
                    {
                        BindingNames.Collect(declarator.Id, names ??= []);
                    }
                    break;
                case FunctionDeclaration { Id: { } id }:
                    (names ??= []).Add(id.Name);
                    break;
                case ClassDeclaration { Id: { } id }:
                    (names ??= []).Add(id.Name);
                    break;
            }
        }

        return names;
    }

    private static List<string>? LexicalNames(Node? head)
        => head is VariableStatement variable ? LexicalNames([variable]) : null;

    protected override Node VisitFunctionDeclaration(FunctionDeclaration node)
    {
        var entered = EnterFunction(null, node.Parameters, node.Body);
        base.VisitFunctionDeclaration(node);
        Leave(entered);
        return node;
    }

    protected override Node VisitFunctionExpression(FunctionExpression node)
    {
        var entered = EnterFunction(node.Id?.Name, node.Parameters, node.Body);
        base.VisitFunctionExpression(node);
        Leave(entered);
        return node;
    }

    protected override Node VisitArrowFunctionExpression(ArrowFunctionExpression node)
    {
        var entered = EnterFunction(null, node.Parameters, node.Body);
        base.VisitArrowFunctionExpression(node);
        Leave(entered);
        return node;
    }

    protected override Node VisitClassExpression(ClassExpression node)
    {
        var entered = Enter(node.Id is { } id ? [id.Name] : null);
        base.VisitClassExpression(node);
        Leave(entered);
        return node;
    }

    protected override Node VisitStaticBlock(StaticBlock node)
    {
        var names = LexicalNames(node.Body) ?? [];
        VarCollector.Collect(node.Body, names);
        var entered = Enter(names);
        base.VisitStaticBlock(node);
        Leave(entered);
        return node;
    }

    protected override Node VisitBlockStatement(BlockStatement node)
    {
        var entered = Enter(LexicalNames(node.Body));
        base.VisitBlockStatement(node);
        Leave(entered);
        return node;
    }

    protected override Node VisitSwitchStatement(SwitchStatement node)
    {
        node.Discriminant = Ex(node.Discriminant);
        var names = new List<string>();

        foreach (var clause in node.Cases)
        {
            names.AddRange(LexicalNames(clause.Body) ?? []);
        }

        var entered = Enter(names);
        RewriteList(node.Cases);
        Leave(entered);
        return node;
    }

    protected override Node VisitCatchClause(CatchClause node)
    {
        var names = new List<string>();
        BindingNames.Collect(node.Param, names);
        var entered = Enter(names);
        base.VisitCatchClause(node);
        Leave(entered);
        return node;
    }

    protected override Node VisitForStatement(ForStatement node)
    {
        var entered = Enter(LexicalNames(node.Init));
        base.VisitForStatement(node);
        Leave(entered);
        return node;
    }

    protected override Node VisitForInStatement(ForInStatement node)
    {
        var entered = Enter(LexicalNames(node.Left));
        base.VisitForInStatement(node);
        Leave(entered);
        return node;
    }

    protected override Node VisitForOfStatement(ForOfStatement node)
    {
        var entered = Enter(LexicalNames(node.Left));
        base.VisitForOfStatement(node);
        Leave(entered);
        return node;
    }

    // -- names that are no variables --------------------------------------------

    protected override Node VisitMemberExpression(MemberExpression node)
    {
        node.Object = Ex(node.Object);

        if (node.Computed)
        {
            node.Property = Nd(node.Property);
        }

        return node;
    }

    protected override Node VisitMethodDefinition(MethodDefinition node)
    {
        RewriteList(node.Decorators);

        if (node.Computed)
        {
            node.Key = Nd(node.Key);
        }

        node.Value = Ch(node.Value);
        return node;
    }

    protected override Node VisitPropertyDefinition(PropertyDefinition node)
    {
        RewriteList(node.Decorators);

        if (node.Computed)
        {
            node.Key = Nd(node.Key);
        }

        node.Value = ExOpt(node.Value);
        return node;
    }

    protected override Node VisitProperty(Property node)
    {
        if (node.Shorthand)
        {
            if (!ReferenceEquals(node.Key, node.Value))
            {
                // The default within a pattern: `{ a = count }`
                node.Value = NdOpt(node.Value);
            }
            else if (node.Key is Identifier id && Look(id) is { } followed)
            {
                node.Key = new Identifier(id.Name) { Start = id.Start, End = id.End };
                node.Value = followed;
                node.Shorthand = false;
            }

            return node;
        }

        if (node.Computed)
        {
            node.Key = Nd(node.Key);
        }

        node.Value = NdOpt(node.Value);
        return node;
    }
}

/// <summary>Lists the variables declared by <c>var</c> anywhere below some statements,
/// apart from those of nested functions.</summary>
internal sealed class VarCollector : AstRewriter
{
    private readonly ICollection<string> _names;

    private VarCollector(ICollection<string> names) => _names = names;

    public static void Collect(IList<Statement> body, ICollection<string> names)
    {
        var collector = new VarCollector(names);

        foreach (var statement in body)
        {
            collector.Visit(statement);
        }
    }

    protected override Node Dispatch(Node node) => node switch
    {
        VariableStatement variable => Add(variable),
        // Neither expressions nor functions can declare a `var` for the outside. Imports
        // and exports are only found at the top level, where nothing is nested.
        Expression or Declaration => node,
        _ => base.Dispatch(node),
    };

    private VariableStatement Add(VariableStatement node)
    {
        if (node.DeclarationKind == VariableKind.Var)
        {
            foreach (var declarator in node.Declarations)
            {
                BindingNames.Collect(declarator.Id, _names);
            }
        }

        return node;
    }
}
