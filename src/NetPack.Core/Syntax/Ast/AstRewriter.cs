namespace NetPack.Syntax.Ast;

using System.Collections.Generic;

/// <summary>
/// A depth-first tree rewriter over the NetPack AST. The default behaviour
/// visits every child in place and returns each node unchanged, so subclasses
/// only override the handful of node kinds they care about.
///
/// Because AST nodes are mutable, rewrites happen in place: a <c>VisitXxx</c>
/// override may mutate the node's children or return an entirely different node
/// (e.g. lowering a <see cref="JsxElement"/> into a <see cref="CallExpression"/>).
/// The parent slot is updated with whatever the visit returns.
///
/// The same class serves read-only consumers (dependency collection): they
/// override the interesting <c>VisitXxx</c> methods, record what they need, call
/// <c>base.VisitXxx</c> to recurse, and return the node unchanged.
/// </summary>
public abstract class AstRewriter
{
    public Node? Visit(Node? node) => node is null ? null : StackGuard.IsLow ? DispatchOnNewStack(node) : Dispatch(node);

    private Node DispatchOnNewStack(Node node) => StackGuard.Continue(() => Dispatch(node));

    // By the kind instead of the type: identifiers and literals, i.e. most nodes, would be compared
    // with all of these types first.
    protected virtual Node Dispatch(Node node) => node.Kind switch
    {
        NodeKind.SourceFile => VisitSourceFile((SourceFile)node),

        // statements
        NodeKind.ImportDeclaration => VisitImportDeclaration((ImportDeclaration)node),
        NodeKind.ExportNamedDeclaration => VisitExportNamedDeclaration((ExportNamedDeclaration)node),
        NodeKind.ExportDefaultDeclaration => VisitExportDefaultDeclaration((ExportDefaultDeclaration)node),
        NodeKind.ExportAllDeclaration => VisitExportAllDeclaration((ExportAllDeclaration)node),
        NodeKind.VariableStatement => VisitVariableStatement((VariableStatement)node),
        NodeKind.VariableDeclarator => VisitVariableDeclarator((VariableDeclarator)node),
        NodeKind.FunctionDeclaration => VisitFunctionDeclaration((FunctionDeclaration)node),
        NodeKind.ClassDeclaration => VisitClassDeclaration((ClassDeclaration)node),
        NodeKind.ClassBody => VisitClassBody((ClassBody)node),
        NodeKind.MethodDefinition => VisitMethodDefinition((MethodDefinition)node),
        NodeKind.PropertyDefinition => VisitPropertyDefinition((PropertyDefinition)node),
        NodeKind.StaticBlock => VisitStaticBlock((StaticBlock)node),
        NodeKind.Decorator => VisitDecorator((Decorator)node),
        NodeKind.ExpressionStatement => VisitExpressionStatement((ExpressionStatement)node),
        NodeKind.BlockStatement => VisitBlockStatement((BlockStatement)node),
        NodeKind.ReturnStatement => VisitReturnStatement((ReturnStatement)node),
        NodeKind.IfStatement => VisitIfStatement((IfStatement)node),
        NodeKind.WhileStatement => VisitWhileStatement((WhileStatement)node),
        NodeKind.DoWhileStatement => VisitDoWhileStatement((DoWhileStatement)node),
        NodeKind.ForStatement => VisitForStatement((ForStatement)node),
        NodeKind.ForInStatement => VisitForInStatement((ForInStatement)node),
        NodeKind.ForOfStatement => VisitForOfStatement((ForOfStatement)node),
        NodeKind.ThrowStatement => VisitThrowStatement((ThrowStatement)node),
        NodeKind.TryStatement => VisitTryStatement((TryStatement)node),
        NodeKind.CatchClause => VisitCatchClause((CatchClause)node),
        NodeKind.SwitchStatement => VisitSwitchStatement((SwitchStatement)node),
        NodeKind.SwitchCase => VisitSwitchCase((SwitchCase)node),
        NodeKind.LabeledStatement => VisitLabeledStatement((LabeledStatement)node),

        // clauses
        NodeKind.Parameter => VisitParameter((Parameter)node),
        NodeKind.Property => VisitProperty((Property)node),

        // expressions
        NodeKind.TemplateLiteral => VisitTemplateLiteral((TemplateLiteral)node),
        NodeKind.TaggedTemplateExpression => VisitTaggedTemplateExpression((TaggedTemplateExpression)node),
        NodeKind.ArrayExpression => VisitArrayExpression((ArrayExpression)node),
        NodeKind.ObjectExpression => VisitObjectExpression((ObjectExpression)node),
        NodeKind.SpreadElement => VisitSpreadElement((SpreadElement)node),
        NodeKind.ParenthesizedExpression => VisitParenthesizedExpression((ParenthesizedExpression)node),
        NodeKind.MemberExpression => VisitMemberExpression((MemberExpression)node),
        NodeKind.CallExpression => VisitCallExpression((CallExpression)node),
        NodeKind.NewExpression => VisitNewExpression((NewExpression)node),
        NodeKind.ImportExpression => VisitImportExpression((ImportExpression)node),
        NodeKind.UnaryExpression => VisitUnaryExpression((UnaryExpression)node),
        NodeKind.UpdateExpression => VisitUpdateExpression((UpdateExpression)node),
        NodeKind.BinaryExpression => VisitBinaryExpression((BinaryExpression)node),
        NodeKind.LogicalExpression => VisitLogicalExpression((LogicalExpression)node),
        NodeKind.AssignmentExpression => VisitAssignmentExpression((AssignmentExpression)node),
        NodeKind.ConditionalExpression => VisitConditionalExpression((ConditionalExpression)node),
        NodeKind.SequenceExpression => VisitSequenceExpression((SequenceExpression)node),
        NodeKind.AwaitExpression => VisitAwaitExpression((AwaitExpression)node),
        NodeKind.YieldExpression => VisitYieldExpression((YieldExpression)node),
        NodeKind.FunctionExpression => VisitFunctionExpression((FunctionExpression)node),
        NodeKind.ClassExpression => VisitClassExpression((ClassExpression)node),
        NodeKind.ArrowFunctionExpression => VisitArrowFunctionExpression((ArrowFunctionExpression)node),

        // jsx
        NodeKind.JsxElement => VisitJsxElement((JsxElement)node),
        NodeKind.JsxFragment => VisitJsxFragment((JsxFragment)node),
        NodeKind.JsxOpeningElement => VisitJsxOpeningElement((JsxOpeningElement)node),
        NodeKind.JsxAttribute => VisitJsxAttribute((JsxAttribute)node),
        NodeKind.JsxSpreadAttribute => VisitJsxSpreadAttribute((JsxSpreadAttribute)node),
        NodeKind.JsxExpressionContainer => VisitJsxExpressionContainer((JsxExpressionContainer)node),
        NodeKind.JsxMemberExpression => VisitJsxMemberExpression((JsxMemberExpression)node),
        NodeKind.JsxText => VisitJsxText((JsxText)node),

        // leaves (identifiers, literals, this/super, meta, jsx names, raw, …)
        _ => node,
    };

    // -- casting helpers ---------------------------------------------------

    protected Expression Ex(Expression e) => (Expression)Visit(e)!;
    protected Expression? ExOpt(Expression? e) => e is null ? null : (Expression)Visit(e)!;
    protected Statement St(Statement s) => (Statement)Visit(s)!;
    protected Statement? StOpt(Statement? s) => s is null ? null : (Statement)Visit(s)!;
    protected Node Nd(Node n) => Visit(n)!;
    protected Node? NdOpt(Node? n) => n is null ? null : Visit(n)!;
    protected T Ch<T>(T n) where T : Node => (T)Visit(n)!;
    protected T? ChOpt<T>(T? n) where T : Node => n is null ? null : (T)Visit(n)!;

    protected void RewriteList<T>(IList<T> list) where T : Node
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (Visit(list[i]) is T rewritten)
            {
                list[i] = rewritten;
            }
        }
    }

    protected void RewriteElements(IList<Expression?> list)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is Expression e && Visit(e) is Expression r)
            {
                list[i] = r;
            }
        }
    }

    // -- statements --------------------------------------------------------

    protected virtual Node VisitSourceFile(SourceFile node)
    {
        RewriteList(node.Body);
        return node;
    }

    protected virtual Node VisitImportDeclaration(ImportDeclaration node)
    {
        RewriteList(node.Specifiers);
        return node;
    }

    protected virtual Node VisitExportNamedDeclaration(ExportNamedDeclaration node)
    {
        node.Declaration = StOpt(node.Declaration);
        RewriteList(node.Specifiers);
        return node;
    }

    protected virtual Node VisitExportDefaultDeclaration(ExportDefaultDeclaration node)
    {
        node.Declaration = Nd(node.Declaration);
        return node;
    }

    protected virtual Node VisitExportAllDeclaration(ExportAllDeclaration node) => node;

    protected virtual Node VisitVariableStatement(VariableStatement node)
    {
        RewriteList(node.Declarations);
        return node;
    }

    protected virtual Node VisitVariableDeclarator(VariableDeclarator node)
    {
        node.Id = Nd(node.Id);
        node.Init = ExOpt(node.Init);
        return node;
    }

    protected virtual Node VisitFunctionDeclaration(FunctionDeclaration node)
    {
        RewriteList(node.Parameters);
        node.Body = Ch(node.Body);
        return node;
    }

    protected virtual Node VisitClassDeclaration(ClassDeclaration node)
    {
        RewriteList(node.Decorators);
        node.SuperClass = ExOpt(node.SuperClass);
        node.Body = Ch(node.Body);
        return node;
    }

    protected virtual Node VisitClassBody(ClassBody node)
    {
        RewriteList(node.Members);
        return node;
    }

    protected virtual Node VisitMethodDefinition(MethodDefinition node)
    {
        RewriteList(node.Decorators);
        node.Key = Nd(node.Key);
        node.Value = Ch(node.Value);
        return node;
    }

    protected virtual Node VisitPropertyDefinition(PropertyDefinition node)
    {
        RewriteList(node.Decorators);
        node.Key = Nd(node.Key);
        node.Value = ExOpt(node.Value);
        return node;
    }

    protected virtual Node VisitStaticBlock(StaticBlock node)
    {
        RewriteList(node.Body);
        return node;
    }

    protected virtual Node VisitDecorator(Decorator node)
    {
        node.Expression = Ex(node.Expression);
        return node;
    }

    protected virtual Node VisitExpressionStatement(ExpressionStatement node)
    {
        node.Expression = Ex(node.Expression);
        return node;
    }

    protected virtual Node VisitBlockStatement(BlockStatement node)
    {
        RewriteList(node.Body);
        return node;
    }

    protected virtual Node VisitReturnStatement(ReturnStatement node)
    {
        node.Argument = ExOpt(node.Argument);
        return node;
    }

    protected virtual Node VisitIfStatement(IfStatement node)
    {
        node.Test = Ex(node.Test);
        node.Consequent = St(node.Consequent);
        node.Alternate = StOpt(node.Alternate);
        return node;
    }

    protected virtual Node VisitWhileStatement(WhileStatement node)
    {
        node.Test = Ex(node.Test);
        node.Body = St(node.Body);
        return node;
    }

    protected virtual Node VisitDoWhileStatement(DoWhileStatement node)
    {
        node.Body = St(node.Body);
        node.Test = Ex(node.Test);
        return node;
    }

    protected virtual Node VisitForStatement(ForStatement node)
    {
        node.Init = NdOpt(node.Init);
        node.Test = ExOpt(node.Test);
        node.Update = ExOpt(node.Update);
        node.Body = St(node.Body);
        return node;
    }

    protected virtual Node VisitForInStatement(ForInStatement node)
    {
        node.Left = Nd(node.Left);
        node.Right = Ex(node.Right);
        node.Body = St(node.Body);
        return node;
    }

    protected virtual Node VisitForOfStatement(ForOfStatement node)
    {
        node.Left = Nd(node.Left);
        node.Right = Ex(node.Right);
        node.Body = St(node.Body);
        return node;
    }

    protected virtual Node VisitThrowStatement(ThrowStatement node)
    {
        node.Argument = Ex(node.Argument);
        return node;
    }

    protected virtual Node VisitTryStatement(TryStatement node)
    {
        node.Block = Ch(node.Block);
        node.Handler = ChOpt(node.Handler);
        node.Finalizer = ChOpt(node.Finalizer);
        return node;
    }

    protected virtual Node VisitCatchClause(CatchClause node)
    {
        node.Param = NdOpt(node.Param);
        node.Body = Ch(node.Body);
        return node;
    }

    protected virtual Node VisitSwitchStatement(SwitchStatement node)
    {
        node.Discriminant = Ex(node.Discriminant);
        RewriteList(node.Cases);
        return node;
    }

    protected virtual Node VisitSwitchCase(SwitchCase node)
    {
        node.Test = ExOpt(node.Test);
        RewriteList(node.Body);
        return node;
    }

    protected virtual Node VisitLabeledStatement(LabeledStatement node)
    {
        node.Body = St(node.Body);
        return node;
    }

    protected virtual Node VisitParameter(Parameter node)
    {
        node.Pattern = Nd(node.Pattern);
        node.Initializer = ExOpt(node.Initializer);
        return node;
    }

    protected virtual Node VisitProperty(Property node)
    {
        node.Key = Nd(node.Key);
        node.Value = NdOpt(node.Value);
        return node;
    }

    // -- expressions -------------------------------------------------------

    protected virtual Node VisitTemplateLiteral(TemplateLiteral node)
    {
        RewriteList(node.Expressions);
        return node;
    }

    protected virtual Node VisitTaggedTemplateExpression(TaggedTemplateExpression node)
    {
        node.Tag = Ex(node.Tag);
        node.Quasi = Ch(node.Quasi);
        return node;
    }

    protected virtual Node VisitArrayExpression(ArrayExpression node)
    {
        RewriteElements(node.Elements);
        return node;
    }

    protected virtual Node VisitObjectExpression(ObjectExpression node)
    {
        RewriteList(node.Properties);
        return node;
    }

    protected virtual Node VisitSpreadElement(SpreadElement node)
    {
        node.Argument = Ex(node.Argument);
        return node;
    }

    protected virtual Node VisitParenthesizedExpression(ParenthesizedExpression node)
    {
        node.Expression = Ex(node.Expression);
        return node;
    }

    protected virtual Node VisitMemberExpression(MemberExpression node)
    {
        node.Object = Ex(node.Object);
        node.Property = Nd(node.Property);
        return node;
    }

    protected virtual Node VisitCallExpression(CallExpression node)
    {
        node.Callee = Ex(node.Callee);
        RewriteList(node.Arguments);
        return node;
    }

    protected virtual Node VisitNewExpression(NewExpression node)
    {
        node.Callee = Ex(node.Callee);
        RewriteList(node.Arguments);
        return node;
    }

    protected virtual Node VisitImportExpression(ImportExpression node)
    {
        node.Source = Ex(node.Source);
        node.Options = ExOpt(node.Options);
        return node;
    }

    protected virtual Node VisitUnaryExpression(UnaryExpression node)
    {
        node.Argument = Ex(node.Argument);
        return node;
    }

    protected virtual Node VisitUpdateExpression(UpdateExpression node)
    {
        node.Argument = Ex(node.Argument);
        return node;
    }

    protected virtual Node VisitBinaryExpression(BinaryExpression node)
    {
        if (node.Left is not BinaryExpression)
        {
            node.Left = Ex(node.Left);
            node.Right = Ex(node.Right);
            return node;
        }

        // Left-associative operators nest on the left, so `a + b + c + …` becomes
        // a left spine hundreds/thousands deep. Walk that spine iteratively (rather
        // than recursing through Ex on each Left) so a long chain can't overflow the
        // stack. Visitation order (left operands, then each right) is preserved.
        var spine = new List<BinaryExpression>();
        Expression current = node;
        while (current is BinaryExpression bin)
        {
            spine.Add(bin);
            current = bin.Left;
        }

        var left = Ex(current);
        for (var i = spine.Count - 1; i >= 0; i--)
        {
            var bin = spine[i];
            bin.Left = left;
            bin.Right = Ex(bin.Right);
            left = bin;
        }

        return node;
    }

    protected virtual Node VisitLogicalExpression(LogicalExpression node)
    {
        if (node.Left is not LogicalExpression)
        {
            node.Left = Ex(node.Left);
            node.Right = Ex(node.Right);
            return node;
        }

        // Same left-spine iteration as VisitBinaryExpression, for long `&&`/`||`/`??`
        // chains.
        var spine = new List<LogicalExpression>();
        Expression current = node;
        while (current is LogicalExpression log)
        {
            spine.Add(log);
            current = log.Left;
        }

        var left = Ex(current);
        for (var i = spine.Count - 1; i >= 0; i--)
        {
            var log = spine[i];
            log.Left = left;
            log.Right = Ex(log.Right);
            left = log;
        }

        return node;
    }

    protected virtual Node VisitAssignmentExpression(AssignmentExpression node)
    {
        node.Left = Ex(node.Left);
        node.Right = Ex(node.Right);
        return node;
    }

    protected virtual Node VisitConditionalExpression(ConditionalExpression node)
    {
        node.Test = Ex(node.Test);
        node.Consequent = Ex(node.Consequent);
        node.Alternate = Ex(node.Alternate);
        return node;
    }

    protected virtual Node VisitSequenceExpression(SequenceExpression node)
    {
        RewriteList(node.Expressions);
        return node;
    }

    protected virtual Node VisitAwaitExpression(AwaitExpression node)
    {
        node.Argument = Ex(node.Argument);
        return node;
    }

    protected virtual Node VisitYieldExpression(YieldExpression node)
    {
        node.Argument = ExOpt(node.Argument);
        return node;
    }

    protected virtual Node VisitFunctionExpression(FunctionExpression node)
    {
        RewriteList(node.Parameters);
        node.Body = Ch(node.Body);
        return node;
    }

    protected virtual Node VisitClassExpression(ClassExpression node)
    {
        RewriteList(node.Decorators);
        node.SuperClass = ExOpt(node.SuperClass);
        node.Body = Ch(node.Body);
        return node;
    }

    protected virtual Node VisitArrowFunctionExpression(ArrowFunctionExpression node)
    {
        RewriteList(node.Parameters);
        node.Body = Nd(node.Body);
        return node;
    }

    // -- jsx ---------------------------------------------------------------

    protected virtual Node VisitJsxElement(JsxElement node)
    {
        node.OpeningElement = Ch(node.OpeningElement);
        RewriteList(node.Children);
        node.ClosingElement = ChOpt(node.ClosingElement);
        return node;
    }

    protected virtual Node VisitJsxFragment(JsxFragment node)
    {
        RewriteList(node.Children);
        return node;
    }

    protected virtual Node VisitJsxOpeningElement(JsxOpeningElement node)
    {
        RewriteList(node.Attributes);
        return node;
    }

    protected virtual Node VisitJsxAttribute(JsxAttribute node)
    {
        node.Value = NdOpt(node.Value);
        return node;
    }

    protected virtual Node VisitJsxSpreadAttribute(JsxSpreadAttribute node)
    {
        node.Argument = Ex(node.Argument);
        return node;
    }

    protected virtual Node VisitJsxExpressionContainer(JsxExpressionContainer node)
    {
        node.Expression = ExOpt(node.Expression);
        return node;
    }

    protected virtual Node VisitJsxMemberExpression(JsxMemberExpression node) => node;

    protected virtual Node VisitJsxText(JsxText node) => node;
}
