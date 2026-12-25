namespace NetPack.Graph.Visitors;

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NetPack.Graph.Bundles;
using NetPack.Syntax.Ast;

/// <summary>
/// Replaces JSX by calls of the functions that a package has for it, e.g. those of
/// <c>react/jsx-runtime</c>. In contrast to a factory such as <c>React.createElement</c>, a
/// file does not have to care about where they come from: they are imported here.
///
/// As nothing of the JSX remains, this has to run before the dependencies are collected.
/// </summary>
internal sealed class AutomaticJsx : AstRewriter
{
    private readonly SourceFile _ast;
    private readonly string _importSource;
    private readonly string? _fileName;
    private readonly bool _isModule;

    // What has been used so far, by its name in the package.
    private readonly SortedDictionary<string, string> _helpers = new(System.StringComparer.Ordinal);

    private AutomaticJsx(SourceFile ast, string importSource, string? fileName)
    {
        _ast = ast;
        _importSource = importSource;
        _fileName = fileName;
        _isModule = ast.Body.Any(m => m is ImportDeclaration or ExportNamedDeclaration or ExportDefaultDeclaration or ExportAllDeclaration)
            || !(ast.Source.Contains("require", System.StringComparison.Ordinal) || ast.Source.Contains("exports", System.StringComparison.Ordinal));
    }

    /// <summary>
    /// Lowers all JSX of a module. If a <paramref name="fileName"/> is given, the runtime for
    /// the development is used, which gets to know the position of each element.
    /// </summary>
    public static void Lower(SourceFile ast, string importSource, string? fileName)
    {
        var lowering = new AutomaticJsx(ast, importSource, fileName);
        lowering.Visit(ast);
        lowering.AddImports();
    }

    protected override Node VisitJsxElement(JsxElement node)
    {
        var type = JsxNames.GetExpression(node.OpeningElement.Name);
        var properties = new List<Node>();
        var key = default(Expression);
        var hasSpread = false;
        var isKeyLast = false;

        foreach (var attribute in node.OpeningElement.Attributes)
        {
            if (attribute is JsxSpreadAttribute spread)
            {
                properties.Add(new SpreadElement(Ex(spread.Argument)));
                hasSpread = true;
            }
            else if (attribute is JsxAttribute { Name: JsxIdentifier { Name: "key" } } keyed)
            {
                key = GetValue(keyed);
                isKeyLast = hasSpread;
            }
            else if (attribute is JsxAttribute named)
            {
                properties.Add(CreateProperty(JsxNames.GetText(named.Name), GetValue(named)));
            }
        }

        var children = node.OpeningElement.SelfClosing ? [] : GetChildren(node.Children);

        if (key is not null && isKeyLast)
        {
            // In `<a {...props} key="b" />` it depends on the order whose key it is. The new
            // functions do not know about that.
            properties.Add(CreateProperty("key", key));
            return At(new CallExpression(Use("createElement"), [type, new ObjectExpression(properties), .. children], false) { IsPure = true }, node);
        }

        return Create(node, type, properties, key, children);
    }

    protected override Node VisitJsxFragment(JsxFragment node)
        => Create(node, Use("Fragment"), [], null, GetChildren(node.Children));

    private Expression Create(Expression origin, Expression type, List<Node> properties, Expression? key, List<Expression> children)
    {
        // Several children that are written down one by one do not need a key, contrary to
        // those of an array. That is what `jsxs` stands for.
        var isStatic = children.Count > 1 || children is [SpreadElement];

        if (children.Count > 0)
        {
            properties.Add(CreateProperty("children", isStatic ? new ArrayExpression([.. children]) : children[0]));
        }

        var arguments = new List<Expression> { type, new ObjectExpression(properties) };

        if (_fileName is not null)
        {
            var (line, column) = _ast.GetLineColumn(origin.Start);
            arguments.Add(key ?? Undefined());
            arguments.Add(new BooleanLiteral(isStatic));
            arguments.Add(new ObjectExpression([
                CreateProperty("fileName", new StringLiteral(_fileName, _fileName)),
                CreateProperty("lineNumber", CreateNumber(line + 1)),
                CreateProperty("columnNumber", CreateNumber(column + 1))]));
            return At(new CallExpression(Use("jsxDEV"), arguments, false) { IsPure = true }, origin);
        }

        if (key is not null)
        {
            arguments.Add(key);
        }

        return At(new CallExpression(Use(isStatic ? "jsxs" : "jsx"), arguments, false) { IsPure = true }, origin);
    }

    private Expression GetValue(JsxAttribute node) => node.Value switch
    {
        null => new BooleanLiteral(true),
        JsxExpressionContainer { Expression: null } => new BooleanLiteral(true),
        JsxExpressionContainer { Expression: { } value } => Ex(value),
        StringLiteral text => CreateText(JsxLiterals.DecodeEntities(text.Value)),
        var value => (Expression)Nd(value),
    };

    private List<Expression> GetChildren(IList<Node> children)
    {
        var result = new List<Expression>(children.Count);

        foreach (var child in children)
        {
            switch (child)
            {
                case JsxText text when JsxLiterals.NormalizeText(text.Value) is { } value:
                    result.Add(CreateText(value));
                    break;
                case JsxExpressionContainer { Expression: { } value }:
                    result.Add(Ex(value));
                    break;
                case JsxElement or JsxFragment:
                    result.Add((Expression)Nd(child));
                    break;
            }
        }

        return result;
    }

    // -- imports ---------------------------------------------------------------

    private Expression Use(string name)
    {
        if (!_helpers.TryGetValue(name, out var local))
        {
            local = $"_{name}";

            while (_ast.Source.Contains(local, System.StringComparison.Ordinal))
            {
                local = $"_{local}";
            }

            _helpers[name] = local;
        }

        return new Identifier(local);
    }

    private void AddImports()
    {
        var runtime = _fileName is null ? "jsx-runtime" : "jsx-dev-runtime";
        var statements = new List<Statement>();

        foreach (var group in _helpers.GroupBy(m => m.Key == "createElement" ? _importSource : $"{_importSource}/{runtime}"))
        {
            var source = new StringLiteral(group.Key, group.Key);

            // An import would make a different kind of module out of a CommonJS one.
            statements.Add(_isModule
                ? new ImportDeclaration([.. group.Select(m => new ImportSpecifier(new Identifier(m.Key), new Identifier(m.Value), false))], source, false)
                : new VariableStatement(VariableKind.Const, [new VariableDeclarator(
                    new ObjectExpression([.. group.Select(m => new Property(new Identifier(m.Key), new Identifier(m.Value), PropertyKind.Init, false, false, false))]),
                    new CallExpression(new Identifier("require"), [source], false))]));
        }

        var index = _ast.Body.TakeWhile(m => m is ExpressionStatement { Expression: StringLiteral }).Count();

        for (var i = 0; i < statements.Count; i++)
        {
            _ast.Body.Insert(index + i, statements[i]);
        }
    }

    // -- nodes -----------------------------------------------------------------

    private static T At<T>(T node, Node origin) where T : Node
    {
        (node.Start, node.End) = (origin.Start, origin.End);
        return node;
    }

    private static Property CreateProperty(string name, Expression value)
        => new(CreateText(name), value, PropertyKind.Init, false, false, false);

    private static StringLiteral CreateText(string value) => new(value, value);

    private static NumericLiteral CreateNumber(int value) => new(value.ToString(CultureInfo.InvariantCulture));

    private static UnaryExpression Undefined() => new(Syntax.TokenKind.VoidKeyword, new NumericLiteral("0"));
}
