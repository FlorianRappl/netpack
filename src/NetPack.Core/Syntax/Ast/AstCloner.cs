namespace NetPack.Syntax.Ast;

using System;
using System.Collections.Generic;

/// <summary>
/// Makes an independent copy of a module's tree. Tree shaking, lowering and mangling all
/// work in place, so whoever wants to use a tree more than once — a watcher between two
/// builds, or two bundles that contain the same module — has to hand out copies.
///
/// The parser uses one node for the two names of <c>{ a }</c> (in object literals as well
/// as in <c>import</c> and <c>export</c> lists), and others rely on that. It is one node
/// in the copy, too.
/// </summary>
internal sealed class AstCloner
{
    private readonly Action<Node, Node>? _onCopied;

    private AstCloner(Action<Node, Node>? onCopied) => _onCopied = onCopied;

    /// <summary>Copies <paramref name="file"/>, reporting each node along with its copy
    /// to <paramref name="onCopied"/> if given.</summary>
    public static SourceFile Clone(SourceFile file, Action<Node, Node>? onCopied = null)
    {
        var cloner = new AstCloner(onCopied);
        return new SourceFile(file.FileName, cloner.List(file.Body), file.Diagnostics, file.Source) { Start = file.Start, End = file.End };
    }

    private List<T> List<T>(IList<T> nodes) where T : Node?
    {
        var result = new List<T>(nodes.Count);

        for (var i = 0; i < nodes.Count; i++)
        {
            result.Add(nodes[i] is { } node ? (T)Copy(node) : default!);
        }

        return result;
    }

    private T One<T>(T node) where T : Node => (T)Copy(node);

    private T? Opt<T>(T? node) where T : Node => node is null ? null : (T)Copy(node);

    private Node Copy(Node node)
    {
        // Generated code may consist of thousands of operands in a row, which are nested
        // on the left. Copy those without a recursion for each.
        if (node is BinaryExpression or LogicalExpression)
        {
            return CopyChain((Expression)node);
        }

        return Finish(node, StackGuard.IsLow ? CreateOnNewStack(node) : Create(node));
    }

    private Node CreateOnNewStack(Node node) => StackGuard.Continue(() => Create(node));

    private Node Finish(Node node, Node copy)
    {
        copy.Start = node.Start;
        copy.End = node.End;
        _onCopied?.Invoke(node, copy);
        return copy;
    }

    private Expression CopyChain(Expression node)
    {
        var spine = new Stack<Expression>();
        var current = node;

        while (current is BinaryExpression or LogicalExpression)
        {
            spine.Push(current);
            current = current is BinaryExpression binary ? binary.Left : ((LogicalExpression)current).Left;
        }

        var left = One(current);

        while (spine.TryPop(out var next))
        {
            left = (Expression)Finish(next, next switch
            {
                BinaryExpression n => new BinaryExpression(n.Operator, left, One(n.Right)),
                LogicalExpression n => new LogicalExpression(n.Operator, left, One(n.Right)),
                _ => throw new InvalidOperationException(),
            });
        }

        return left;
    }

    private Node Create(Node node) => node switch
    {
        // expressions
        Identifier n => new Identifier(n.Name),
        PrivateIdentifier n => new PrivateIdentifier(n.Name),
        StringLiteral n => new StringLiteral(n),
        NumericLiteral n => new NumericLiteral(n.Raw),
        BigIntLiteral n => new BigIntLiteral(n.Raw),
        BooleanLiteral n => new BooleanLiteral(n.Value),
        NullLiteral => new NullLiteral(),
        RegExpLiteral n => new RegExpLiteral(n.Raw),
        ThisExpression => new ThisExpression(),
        SuperExpression => new SuperExpression(),
        MetaProperty n => new MetaProperty(n.Meta, n.Property),
        Raw n => new Raw(n.Text),
        MemberExpression n => new MemberExpression(One(n.Object), One(n.Property), n.Computed, n.Optional),
        CallExpression n => new CallExpression(One(n.Callee), List(n.Arguments), n.Optional) { IsPure = n.IsPure },
        NewExpression n => new NewExpression(One(n.Callee), List(n.Arguments)) { IsPure = n.IsPure },
        ObjectExpression n => new ObjectExpression(List(n.Properties)),
        Property n => CreateProperty(n),
        ArrayExpression n => new ArrayExpression(List(n.Elements)),
        SpreadElement n => new SpreadElement(One(n.Argument)),
        ParenthesizedExpression n => new ParenthesizedExpression(One(n.Expression)),
        UnaryExpression n => new UnaryExpression(n.Operator, One(n.Argument)),
        UpdateExpression n => new UpdateExpression(n.Operator, One(n.Argument), n.Prefix),
        AssignmentExpression n => new AssignmentExpression(n.Operator, One(n.Left), One(n.Right)),
        ConditionalExpression n => new ConditionalExpression(One(n.Test), One(n.Consequent), One(n.Alternate)),
        SequenceExpression n => new SequenceExpression(List(n.Expressions)),
        ArrowFunctionExpression n => new ArrowFunctionExpression(List(n.Parameters), One(n.Body), n.Async),
        FunctionExpression n => new FunctionExpression(Opt(n.Id), List(n.Parameters), One(n.Body), n.Async, n.Generator),
        ClassExpression n => new ClassExpression(Opt(n.Id), Opt(n.SuperClass), One(n.Body)) { Decorators = List(n.Decorators) },
        Parameter n => new Parameter(One(n.Pattern), Opt(n.Initializer), n.Rest),
        TemplateElement n => new TemplateElement(n.Cooked, n.Raw, n.Tail),
        TemplateLiteral n => new TemplateLiteral(List(n.Quasis), List(n.Expressions)),
        TaggedTemplateExpression n => new TaggedTemplateExpression(One(n.Tag), One(n.Quasi)),
        ImportExpression n => new ImportExpression(One(n.Source), Opt(n.Options)),
        AwaitExpression n => new AwaitExpression(One(n.Argument)),
        YieldExpression n => new YieldExpression(Opt(n.Argument), n.Delegated),

        // statements
        ExpressionStatement n => new ExpressionStatement(One(n.Expression)),
        VariableStatement n => new VariableStatement(n.DeclarationKind, List(n.Declarations)),
        VariableDeclarator n => new VariableDeclarator(One(n.Id), Opt(n.Init)),
        FunctionDeclaration n => new FunctionDeclaration(Opt(n.Id), List(n.Parameters), One(n.Body), n.Async, n.Generator),
        ClassDeclaration n => new ClassDeclaration(Opt(n.Id), Opt(n.SuperClass), One(n.Body), List(n.Decorators)),
        ClassBody n => new ClassBody(List(n.Members)),
        MethodDefinition n => new MethodDefinition(One(n.Key), One(n.Value), n.MethodKind, n.Computed, n.Static, List(n.Decorators)),
        PropertyDefinition n => new PropertyDefinition(One(n.Key), Opt(n.Value), n.Computed, n.Static, List(n.Decorators)) { Accessor = n.Accessor },
        StaticBlock n => new StaticBlock(List(n.Body)),
        Decorator n => new Decorator(One(n.Expression)),
        BlockStatement n => new BlockStatement(List(n.Body)) { Source = n.Source },
        ReturnStatement n => new ReturnStatement(Opt(n.Argument)),
        IfStatement n => new IfStatement(One(n.Test), One(n.Consequent), Opt(n.Alternate)),
        ForStatement n => new ForStatement(Opt(n.Init), Opt(n.Test), Opt(n.Update), One(n.Body)),
        ForInStatement n => new ForInStatement(One(n.Left), One(n.Right), One(n.Body)),
        ForOfStatement n => new ForOfStatement(One(n.Left), One(n.Right), One(n.Body), n.Await),
        WhileStatement n => new WhileStatement(One(n.Test), One(n.Body)),
        DoWhileStatement n => new DoWhileStatement(One(n.Body), One(n.Test)),
        ThrowStatement n => new ThrowStatement(One(n.Argument)),
        TryStatement n => new TryStatement(One(n.Block), Opt(n.Handler), Opt(n.Finalizer)),
        CatchClause n => new CatchClause(Opt(n.Param), One(n.Body)),
        SwitchStatement n => new SwitchStatement(One(n.Discriminant), List(n.Cases)),
        SwitchCase n => new SwitchCase(Opt(n.Test), List(n.Body)),
        BreakStatement n => new BreakStatement(n.Label),
        ContinueStatement n => new ContinueStatement(n.Label),
        LabeledStatement n => new LabeledStatement(n.Label, One(n.Body)),
        EmptyStatement => new EmptyStatement(),
        DebuggerStatement => new DebuggerStatement(),
        TypeOnlyDeclaration n => new TypeOnlyDeclaration(n.Kind, n.Name),

        // modules
        ImportDeclaration n => new ImportDeclaration(List(n.Specifiers), One(n.Source), n.TypeOnly) { Attributes = n.Attributes },
        ImportDefaultSpecifier n => new ImportDefaultSpecifier(One(n.Local)),
        ImportNamespaceSpecifier n => new ImportNamespaceSpecifier(One(n.Local)),
        ImportSpecifier n => CreateImportSpecifier(n),
        ExportNamedDeclaration n => new ExportNamedDeclaration(Opt(n.Declaration), List(n.Specifiers), Opt(n.Source), n.TypeOnly) { Attributes = n.Attributes },
        ExportSpecifier n => CreateExportSpecifier(n),
        ExportDefaultDeclaration n => new ExportDefaultDeclaration(One(n.Declaration)),
        ExportAllDeclaration n => new ExportAllDeclaration(One(n.Source), Opt(n.Exported)) { Attributes = n.Attributes },

        // JSX
        JsxElement n => new JsxElement(One(n.OpeningElement), List(n.Children), Opt(n.ClosingElement)),
        JsxFragment n => new JsxFragment(List(n.Children)),
        JsxOpeningElement n => new JsxOpeningElement(One(n.Name), List(n.Attributes), n.SelfClosing),
        JsxClosingElement n => new JsxClosingElement(One(n.Name)),
        JsxAttribute n => new JsxAttribute(One(n.Name), Opt(n.Value)),
        JsxSpreadAttribute n => new JsxSpreadAttribute(One(n.Argument)),
        JsxExpressionContainer n => new JsxExpressionContainer(Opt(n.Expression)),
        JsxText n => new JsxText(n.Value),
        JsxIdentifier n => new JsxIdentifier(n.Name),
        JsxMemberExpression n => new JsxMemberExpression(One(n.Object), One(n.Property)),
        JsxNamespacedName n => new JsxNamespacedName(One(n.Namespace), One(n.Name)),

        _ => throw new NotSupportedException($"Cannot copy '{node.Kind}'."),
    };

    private Property CreateProperty(Property node)
    {
        var key = One(node.Key);
        var value = ReferenceEquals(node.Key, node.Value) ? key : Opt(node.Value);
        return new Property(key, value, node.PropertyKind, node.Computed, node.Shorthand, node.Method);
    }

    private ImportSpecifier CreateImportSpecifier(ImportSpecifier node)
    {
        var local = One(node.Local);
        return new ImportSpecifier(ReferenceEquals(node.Imported, node.Local) ? local : One(node.Imported), local, node.TypeOnly);
    }

    private ExportSpecifier CreateExportSpecifier(ExportSpecifier node)
    {
        var local = One(node.Local);
        return new ExportSpecifier(local, ReferenceEquals(node.Exported, node.Local) ? local : One(node.Exported), node.TypeOnly);
    }
}
