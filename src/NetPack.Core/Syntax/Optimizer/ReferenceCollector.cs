namespace NetPack.Syntax.Optimizer;

using System.Collections.Generic;
using NetPack.Syntax.Ast;

/// <summary>
/// Collects the set of top-level binding names referenced by a statement,
/// ignoring references that are shadowed by a local declaration. It errs on the
/// safe side: when unsure whether a name is shadowed it treats the reference as
/// a real use, so the tree shaker can only ever keep more code, never remove
/// something that is still needed.
/// </summary>
internal sealed class ReferenceCollector
{
    private readonly HashSet<string> _top;
    // Like the scopes this is only created if there is something to put into it.
    private HashSet<string>? _uses;
    // One entry per open scope; the set is only created once the scope declares a
    // name that matters, which most scopes never do.
    private readonly List<HashSet<string>?> _scopes = new();

    private readonly IReadOnlyList<string> _jsxNames;

    private ReferenceCollector(HashSet<string> top, IReadOnlyList<string> jsxNames)
    {
        _top = top;
        _jsxNames = jsxNames;
    }

    public static IReadOnlyCollection<string> Collect(Node root, HashSet<string> topNames, IReadOnlyList<string>? jsxNames = null)
    {
        var collector = new ReferenceCollector(topNames, jsxNames ?? []);
        if (root is Statement statement)
        {
            collector.VisitStatement(statement);
        }
        else
        {
            collector.Visit(root);
        }
        return collector._uses ?? (IReadOnlyCollection<string>)[];
    }

    private bool Shadowed(string name)
    {
        for (var i = 0; i < _scopes.Count; i++)
        {
            if (_scopes[i]?.Contains(name) == true) return true;
        }
        return false;
    }

    private void Declare(string name)
    {
        // Only top-level names are ever looked up, so nothing else can shadow.
        if (_scopes.Count > 0 && _top.Contains(name))
        {
            (_scopes[^1] ??= new HashSet<string>(System.StringComparer.Ordinal)).Add(name);
        }
    }

    private void Use(string name)
    {
        if (_top.Contains(name) && !Shadowed(name))
        {
            (_uses ??= new HashSet<string>(System.StringComparer.Ordinal)).Add(name);
        }
    }

    private void PushScope() => _scopes.Add(null);

    private void PopScope() => _scopes.RemoveAt(_scopes.Count - 1);

    private void DeclarePattern(Node pattern)
    {
        if (StackGuard.IsLow)
        {
            StackGuard.Continue(static m => m.self.DeclarePattern(m.pattern), (self: this, pattern));
            return;
        }

        switch (pattern)
        {
            case Identifier id:
                Declare(id.Name);
                break;
            case ObjectExpression obj:
                foreach (var member in obj.Properties.Each())
                {
                    if (member is SpreadElement spread) DeclarePattern(spread.Argument);
                    else if (member is Property property)
                    {
                        if (property.Computed && property.Key is Expression key) Visit(key);
                        if (property.Shorthand)
                        {
                            DeclarePattern(property.Key);
                            // `{ a = fallback }`
                            if (!ReferenceEquals(property.Key, property.Value)) Visit(property.Value);
                        }
                        else if (property.Value is not null) DeclarePattern(property.Value);
                    }
                }
                break;
            case ArrayExpression arr:
                foreach (var element in arr.Elements.Each())
                {
                    if (element is SpreadElement spread) DeclarePattern(spread.Argument);
                    else if (element is not null) DeclarePattern(element);
                }
                break;
            case AssignmentExpression assign:
                DeclarePattern(assign.Left);
                Visit(assign.Right);
                break;
        }
    }

    private void EnterFunction(IList<Parameter> parameters, Node? body)
    {
        PushScope();
        foreach (var parameter in parameters.Each())
        {
            DeclarePattern(parameter.Pattern);
            if (parameter.Initializer is not null) Visit(parameter.Initializer);
        }
        if (body is BlockStatement block)
        {
            foreach (var statement in block.Body.Each()) VisitStatement(statement);
        }
        else if (body is Expression expression)
        {
            Visit(expression);
        }
        PopScope();
    }

    // -- statements --------------------------------------------------------

    private void VisitStatement(Statement? statement)
    {
        if (StackGuard.IsLow)
        {
            VisitStatementOnNewStack(statement);
            return;
        }

        switch (statement)
        {
            case null:
            case EmptyStatement:
            case DebuggerStatement:
            case TypeOnlyDeclaration:
                break;
            case BlockStatement block:
                PushScope();
                foreach (var s in block.Body.Each()) VisitStatement(s);
                PopScope();
                break;
            case VariableStatement variable:
                foreach (var declarator in variable.Declarations.Each())
                {
                    DeclarePattern(declarator.Id);
                    if (declarator.Init is not null) Visit(declarator.Init);
                }
                break;
            case FunctionDeclaration func:
                if (func.Id is not null) Declare(func.Id.Name);
                EnterFunction(func.Parameters, func.Body);
                break;
            case ClassDeclaration cls:
                foreach (var d in cls.Decorators.Each()) Visit(d.Expression);
                if (cls.Id is not null) Declare(cls.Id.Name);
                if (cls.SuperClass is not null) Visit(cls.SuperClass);
                VisitClassBody(cls.Body);
                break;
            case ExpressionStatement expr:
                Visit(expr.Expression);
                break;
            case ReturnStatement ret:
                if (ret.Argument is not null) Visit(ret.Argument);
                break;
            case IfStatement ifs:
                Visit(ifs.Test);
                VisitStatement(ifs.Consequent);
                VisitStatement(ifs.Alternate);
                break;
            case WhileStatement whi:
                Visit(whi.Test);
                VisitStatement(whi.Body);
                break;
            case DoWhileStatement dow:
                VisitStatement(dow.Body);
                Visit(dow.Test);
                break;
            case ForStatement fors:
                PushScope();
                if (fors.Init is VariableStatement vs) VisitStatement(vs);
                else if (fors.Init is Expression e) Visit(e);
                if (fors.Test is not null) Visit(fors.Test);
                if (fors.Update is not null) Visit(fors.Update);
                VisitStatement(fors.Body);
                PopScope();
                break;
            case ForInStatement forin:
                PushScope();
                VisitForTarget(forin.Left);
                Visit(forin.Right);
                VisitStatement(forin.Body);
                PopScope();
                break;
            case ForOfStatement forof:
                PushScope();
                VisitForTarget(forof.Left);
                Visit(forof.Right);
                VisitStatement(forof.Body);
                PopScope();
                break;
            case ThrowStatement thr:
                Visit(thr.Argument);
                break;
            case TryStatement trys:
                VisitStatement(trys.Block);
                if (trys.Handler is not null)
                {
                    PushScope();
                    if (trys.Handler.Param is not null) DeclarePattern(trys.Handler.Param);
                    foreach (var s in trys.Handler.Body.Body.Each()) VisitStatement(s);
                    PopScope();
                }
                if (trys.Finalizer is not null) VisitStatement(trys.Finalizer);
                break;
            case SwitchStatement sw:
                Visit(sw.Discriminant);
                PushScope();
                foreach (var c in sw.Cases.Each())
                {
                    if (c.Test is not null) Visit(c.Test);
                    foreach (var s in c.Body.Each()) VisitStatement(s);
                }
                PopScope();
                break;
            case LabeledStatement lab:
                VisitStatement(lab.Body);
                break;
            case ImportDeclaration:
                break;
            case ExportNamedDeclaration en:
                if (en.Declaration is not null) VisitStatement(en.Declaration);
                if (en.Source is null)
                {
                    foreach (var specifier in en.Specifiers.Each())
                    {
                        if (specifier.Local is Identifier local) Use(local.Name);
                    }
                }
                break;
            case ExportDefaultDeclaration ed:
                if (ed.Declaration is Statement ds) VisitStatement(ds);
                else if (ed.Declaration is Expression de) Visit(de);
                break;
            case ExportAllDeclaration:
                break;
        }
    }

    private void VisitForTarget(Node left)
    {
        if (left is VariableStatement vs) VisitStatement(vs);
        else if (left is Expression e) Visit(e);
    }

    private void VisitClassBody(ClassBody body)
    {
        foreach (var member in body.Members.Each())
        {
            switch (member)
            {
                case MethodDefinition m:
                    foreach (var d in m.Decorators.Each()) Visit(d.Expression);
                    if (m.Computed && m.Key is Expression mk) Visit(mk);
                    EnterFunction(m.Value.Parameters, m.Value.Body);
                    break;
                case PropertyDefinition f:
                    foreach (var d in f.Decorators.Each()) Visit(d.Expression);
                    if (f.Computed && f.Key is Expression fk) Visit(fk);
                    if (f.Value is not null) Visit(f.Value);
                    break;
                case StaticBlock sb:
                    PushScope();
                    foreach (var s in sb.Body.Each()) VisitStatement(s);
                    PopScope();
                    break;
            }
        }
    }

    // -- expressions -------------------------------------------------------

    private void VisitStatementOnNewStack(Statement? statement) => StackGuard.Continue(() => VisitStatement(statement));

    private void VisitOnNewStack(Node? node) => StackGuard.Continue(() => Visit(node));

    private void Visit(Node? node)
    {
        if (StackGuard.IsLow)
        {
            VisitOnNewStack(node);
            return;
        }

        switch (node)
        {
            case null:
            case NumericLiteral:
            case BigIntLiteral:
            case StringLiteral:
            case BooleanLiteral:
            case NullLiteral:
            case RegExpLiteral:
            case ThisExpression:
            case SuperExpression:
            case PrivateIdentifier:
            case MetaProperty:
            case Raw:
                break;
            case Identifier id:
                Use(id.Name);
                break;
            case TemplateLiteral tpl:
                foreach (var e in tpl.Expressions.Each()) Visit(e);
                break;
            case TaggedTemplateExpression tag:
                Visit(tag.Tag);
                foreach (var e in tag.Quasi.Expressions.Each()) Visit(e);
                break;
            case ArrayExpression arr:
                foreach (var el in arr.Elements.Each()) if (el is not null) Visit(el);
                break;
            case ObjectExpression obj:
                foreach (var member in obj.Properties.Each())
                {
                    if (member is SpreadElement spread) { Visit(spread.Argument); continue; }
                    if (member is not Property property) continue;
                    if (property.Computed && property.Key is Expression key) Visit(key);
                    // `({ a = 1 } = value)` assigns to `a`.
                    else if (property.Shorthand) Visit(property.Key);
                    if (property.Method && property.Value is FunctionExpression method) EnterFunction(method.Parameters, method.Body);
                    else if (property.Value is Expression value) Visit(value);
                }
                break;
            case SpreadElement spreadEl:
                Visit(spreadEl.Argument);
                break;
            case ParenthesizedExpression paren:
                Visit(paren.Expression);
                break;
            case MemberExpression member:
                Visit(member.Object);
                if (member.Computed && member.Property is Expression prop) Visit(prop);
                break;
            case CallExpression call:
                Visit(call.Callee);
                foreach (var a in call.Arguments.Each()) Visit(a);
                break;
            case NewExpression neww:
                Visit(neww.Callee);
                foreach (var a in neww.Arguments.Each()) Visit(a);
                break;
            case ImportExpression imp:
                Visit(imp.Source);
                if (imp.Options is not null) Visit(imp.Options);
                break;
            case UnaryExpression un:
                Visit(un.Argument);
                break;
            case UpdateExpression up:
                Visit(up.Argument);
                break;
            case AwaitExpression aw:
                Visit(aw.Argument);
                break;
            case YieldExpression yi:
                if (yi.Argument is not null) Visit(yi.Argument);
                break;
            case BinaryExpression bin:
                Visit(bin.Left);
                Visit(bin.Right);
                break;
            case LogicalExpression log:
                Visit(log.Left);
                Visit(log.Right);
                break;
            case AssignmentExpression asg:
                Visit(asg.Left);
                Visit(asg.Right);
                break;
            case ConditionalExpression cond:
                Visit(cond.Test);
                Visit(cond.Consequent);
                Visit(cond.Alternate);
                break;
            case SequenceExpression seq:
                foreach (var e in seq.Expressions.Each()) Visit(e);
                break;
            case FunctionExpression fn:
                if (fn.Id is not null) { PushScope(); Declare(fn.Id.Name); EnterFunction(fn.Parameters, fn.Body); PopScope(); }
                else EnterFunction(fn.Parameters, fn.Body);
                break;
            case ArrowFunctionExpression arrow:
                EnterFunction(arrow.Parameters, arrow.Body);
                break;
            case ClassExpression ce:
                if (ce.SuperClass is not null) Visit(ce.SuperClass);
                VisitClassBody(ce.Body);
                break;
            case JsxElement jsx:
                VisitJsx(jsx);
                break;
            case JsxFragment frag:
                foreach (var name in _jsxNames) Use(name);
                foreach (var c in frag.Children.Each()) VisitJsxChild(c);
                break;
            default:
                throw new System.NotSupportedException($"No references known for '{node.Kind}'.");
        }
    }

    private void VisitJsx(JsxElement jsx)
    {
        // The element name is a reference: `<App/>` and `<React.Suspense/>` use
        // the `App` / `React` bindings. Without this, tree-shaking would delete a
        // component that is only ever used from JSX.
        VisitJsxName(jsx.OpeningElement.Name);
        foreach (var name in _jsxNames) Use(name);

        foreach (var attribute in jsx.OpeningElement.Attributes.Each())
        {
            if (attribute is JsxSpreadAttribute spread) Visit(spread.Argument);
            else if (attribute is JsxAttribute { Value: { } value }) VisitJsxChild(value);
        }
        foreach (var child in jsx.Children.Each()) VisitJsxChild(child);
    }

    private void VisitJsxName(JsxName name)
    {
        while (name is JsxMemberExpression member)
        {
            name = member.Object;
        }

        switch (name)
        {
            case JsxIdentifier id: Use(id.Name); break;
            case JsxNamespacedName ns: Use(ns.Namespace.Name); break;
        }
    }

    private void VisitJsxChild(Node child)
    {
        if (child is JsxExpressionContainer { Expression: { } e }) Visit(e);
        // Not directly, as the check for the remaining stack is in there.
        else if (child is JsxElement or JsxFragment) Visit(child);
    }
}
