namespace NetPack.Graph.Visitors;

using System;
using System.Collections.Generic;
using System.Linq;
using NetPack.Syntax;
using NetPack.Syntax.Ast;

/// <summary>
/// What passes that replace newer syntax have in common: they need names that nobody uses,
/// functions from a module that is only part of the build in this case, and have to keep the
/// name of a class or function that has it only because of where it is.
///
/// Such a pass adds an import, so it has to run before the dependencies are collected.
/// </summary>
internal abstract class LoweringRewriter(SourceFile ast, string helpers) : AstRewriter
{
    private readonly bool _isModule = ast.Body.Any(JsVisitor.IsModuleSyntax)
        || !(ast.Source.Contains("require", StringComparison.Ordinal) || ast.Source.Contains("exports", StringComparison.Ordinal));
    private readonly SortedDictionary<string, string> _helpers = new(StringComparer.Ordinal);

    // The names that a class without one gets because of where it is.
    protected readonly Dictionary<ClassExpression, string> _names = [];
    private int _count;

    protected SourceFile Ast => ast;

    // -- names that come from the outside ---------------------------------------

    protected override Node VisitVariableDeclarator(VariableDeclarator node)
    {
        SetName(node.Init, node.Id);
        return base.VisitVariableDeclarator(node);
    }

    protected override Node VisitAssignmentExpression(AssignmentExpression node)
    {
        SetName(node.Right, node.Left);
        return base.VisitAssignmentExpression(node);
    }

    protected override Node VisitProperty(Property node)
    {
        if (!node.Computed && node.Value is Expression value)
        {
            SetName(value, node.Key);
        }

        return base.VisitProperty(node);
    }

    protected override Node VisitPropertyDefinition(PropertyDefinition node)
    {
        if (!node.Computed)
        {
            SetName(node.Value, node.Key);
        }

        return base.VisitPropertyDefinition(node);
    }

    protected override Node VisitExportDefaultDeclaration(ExportDefaultDeclaration node)
    {
        if (node.Declaration is ClassExpression { Id: null } value)
        {
            _names[value] = "default";
        }

        return base.VisitExportDefaultDeclaration(node);
    }

    protected void SetName(Expression? value, Node target)
    {
        if (value is ClassExpression { Id: null } node && GetConstantKey(target) is { } name)
        {
            _names[node] = name;
        }
    }

    /// <summary>
    /// Gives a class or function a name by means of a property, in the way that
    /// <c>{ name: class { } }</c> does.
    /// </summary>
    protected static Expression Named(string? name, Expression node)
        => name is { Length: > 0 }
            // Without brackets this one is the prototype.
            ? new MemberExpression(new ObjectExpression([new Property(Text(name), node, PropertyKind.Init, name == "__proto__", false, false)]), Text(name), true, false)
            : node;

    /// <summary>
    /// Evaluates statements, which end with a <c>return</c>, as an expression.
    /// </summary>
    /// <param name="parts">What may contain an <c>await</c> or <c>yield</c>.</param>
    protected static Expression Evaluate(List<Statement> body, IReadOnlyList<Expression?> parts, Node origin)
    {
        var (isAsync, isGenerator) = (false, false);

        foreach (var part in parts)
        {
            var (hasAwait, hasYield) = SuspensionFinder.Find(part);
            isAsync |= hasAwait;
            isGenerator |= hasYield;
        }

        if (isGenerator)
        {
            var generator = new FunctionExpression(null, [], new BlockStatement(body), isAsync, generator: true);
            return At(new YieldExpression(Call(Member(new ParenthesizedExpression(generator), "call"), new ThisExpression()), delegated: true), origin);
        }

        var call = Call(new ArrowFunctionExpression([], new BlockStatement(body), isAsync));
        return At<Expression>(isAsync ? new AwaitExpression(call) : call, origin);
    }

    // -- nodes -----------------------------------------------------------------

    protected static T At<T>(T node, Node origin) where T : Node
    {
        (node.Start, node.End) = (origin.Start, origin.End);
        return node;
    }

    protected static Identifier Id(string name) => new(name);

    protected static StringLiteral Text(string value) => new(value, value);

    protected static CallExpression Call(Expression callee, params Expression[] arguments) => new(callee, [.. arguments], false);

    protected static MemberExpression Member(Expression target, string name) => new(target, Id(name), false, false);

    protected static AssignmentExpression Assign(Expression target, Expression value) => new(TokenKind.Equals, target, value);

    protected static FunctionExpression Function(string[] parameters, params Statement[] body)
        => new(null, [.. parameters.Select(m => new Parameter(Id(m), null, false))], new BlockStatement([.. body]), false, false);

    protected static Expression Array(IEnumerable<Expression> elements) => new ArrayExpression([.. elements]);

    protected static UnaryExpression Undefined() => new(TokenKind.VoidKeyword, new NumericLiteral("0"));

    /// <summary>Provides the name of a member unless it is not known until it is evaluated.</summary>
    protected static string? GetConstantKey(Node key) => key switch
    {
        Identifier id => id.Name,
        PrivateIdentifier id => id.Name.StartsWith('#') ? id.Name : $"#{id.Name}",
        StringLiteral text => text.Value,
        _ => null,
    };

    // -- helpers ---------------------------------------------------------------

    protected string CreateName(string name)
    {
        string result;

        do
        {
            result = $"_{name}{(_count == 0 ? "" : _count.ToString(System.Globalization.CultureInfo.InvariantCulture))}";
            _count++;
        }
        while (ast.Source.Contains(result, StringComparison.Ordinal));

        return result;
    }

    protected Expression Use(string name)
    {
        if (!_helpers.TryGetValue(name, out var local))
        {
            local = $"_{name}";

            while (ast.Source.Contains(local, StringComparison.Ordinal))
            {
                local = $"_{local}";
            }

            _helpers[name] = local;
        }

        return Id(local);
    }

    protected void AddImport()
    {
        if (_helpers.Count == 0)
        {
            return;
        }

        var source = Text(helpers);
        // An import would make a different kind of module out of a CommonJS one.
        Statement statement = _isModule
            ? new ImportDeclaration([.. _helpers.Select(m => new ImportSpecifier(Id(m.Key), Id(m.Value), false))], source, false)
            : new VariableStatement(VariableKind.Const, [new VariableDeclarator(
                new ObjectExpression([.. _helpers.Select(m => new Property(Id(m.Key), Id(m.Value), PropertyKind.Init, false, false, false))]),
                Call(Id("require"), source))]);
        ast.Body.Insert(ast.Body.TakeWhile(m => m is ExpressionStatement { Expression: StringLiteral }).Count(), statement);
    }

    /// <summary>Looks for an <c>await</c> or <c>yield</c> of the function that contains the
    /// expression.</summary>
    private sealed class SuspensionFinder : AstRewriter
    {
        private bool _isAwait;
        private bool _isYield;

        public static (bool HasAwait, bool HasYield) Find(Expression? node)
        {
            var finder = new SuspensionFinder();
            finder.Visit(node);
            return (finder._isAwait, finder._isYield);
        }

        protected override Node Dispatch(Node node)
        {
            switch (node)
            {
                case FunctionExpression or ArrowFunctionExpression or ClassExpression:
                    return node;
                case AwaitExpression:
                    _isAwait = true;
                    break;
                case YieldExpression:
                    _isYield = true;
                    break;
            }

            return base.Dispatch(node);
        }
    }
}
