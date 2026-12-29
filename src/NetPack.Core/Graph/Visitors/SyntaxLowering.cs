namespace NetPack.Graph.Visitors;

using System;
using System.Collections.Generic;
using System.Linq;
using NetPack.Graph;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using Node = NetPack.Syntax.Ast.Node;

/// <summary>
/// Replaces syntax that the target does not know (see <see cref="SyntaxTarget"/>) by older one
/// that does the same. It does not provide any functions that the target lacks.
///
/// This is about operators and literals; the part for classes is in the other file.
/// </summary>
internal sealed partial class SyntaxLowering : LoweringRewriter
{
    private readonly SyntaxFeatures _missing;
    private readonly List<Diagnostic> _errors = [];
    private readonly List<string> _temporaries = [];
    private Scope _scope = new();
    // The surrounding function may have finished when this code runs, or run it many times.
    private bool _isDetached;
    private int _functions;
    private Node? _plain;

    private SyntaxLowering(SourceFile ast, SyntaxFeatures missing) : base(ast, SyntaxHelpers.ModuleName) => _missing = missing;

    /// <summary>The variables of a function for intermediate results.</summary>
    private sealed class Scope
    {
        public int Count { get; set; }

        public List<string> Names { get; } = [];
    }

    /// <summary>Lowers a module. What cannot be expressed otherwise is added to its
    /// diagnostics.</summary>
    public static void Lower(SourceFile ast, SyntaxTarget target)
    {
        if (target.Missing == SyntaxFeatures.None)
        {
            return;
        }

        var lowering = new SyntaxLowering(ast, target.Missing);
        lowering.Visit(ast);
        lowering.AddImport();
        ast.AddDiagnostics(lowering._errors);
    }

    private bool Lacks(SyntaxFeatures feature) => (_missing & feature) != 0;

    private void Fail(Node node, string what)
    {
        var before = Ast.Source.AsSpan(0, Math.Clamp(node.Start, 0, Ast.Source.Length));
        _errors.Add(new Diagnostic($"{what} not available in the target, and cannot be replaced.", node.Start, before.Count('\n') + 1, before.Length - before.LastIndexOf('\n')));
    }

    // -- variables -------------------------------------------------------------

    private string CreateTemporary()
    {
        if (_isDetached)
        {
            var name = CreateName("t");
            _scope.Names.Add(name);
            return name;
        }

        // Nothing but the expression itself refers to it, so that functions within may have
        // others of the same name.
        if (_scope.Count == _temporaries.Count)
        {
            _temporaries.Add(CreateName("t"));
        }

        var result = _temporaries[_scope.Count++];
        _scope.Names.Add(result);
        return result;
    }

    /// <summary>Makes it possible to use a value several times.</summary>
    /// <param name="node">The expression, which <paramref name="first"/> has to replace.</param>
    private Func<Expression> Capture(Expression node, out Expression first)
    {
        first = node;

        if (Copy(node) is not null)
        {
            return () => Copy(node)!;
        }

        var name = CreateTemporary();
        first = At(new ParenthesizedExpression(At(Assign(Id(name), node), node)), node);
        return () => Id(name);
    }

    // Copies what always has the same value. This includes some that others look for later on.
    private static Expression? Copy(Expression node) => node switch
    {
        Identifier id => At(Id(id.Name), id),
        ThisExpression => At(new ThisExpression(), node),
        MemberExpression { Computed: false, Optional: false, Object: Identifier { Name: "navigator" }, Property: Identifier { Name: "serviceWorker" } } => At(Member(Id("navigator"), "serviceWorker"), node),
        MemberExpression { Computed: false, Optional: false, Object: MetaProperty { Meta: "import", Property: "meta" }, Property: Identifier { Name: "hot" } } => At(Member(new MetaProperty("import", "meta"), "hot"), node),
        _ => null,
    };

    private Scope? EnterFunction(out bool wasDetached)
    {
        var scope = _scope;
        wasDetached = _isDetached;
        _scope = new Scope();
        _isDetached = false;
        _functions++;
        return scope;
    }

    private List<string> LeaveFunction(Scope? scope, bool wasDetached)
    {
        var names = _scope.Names;
        _scope = scope!;
        _isDetached = wasDetached;
        _functions--;
        return names;
    }

    private static void Declare(IList<Statement> body, List<string> names)
    {
        if (names.Count > 0)
        {
            var index = body.TakeWhile(m => m is ExpressionStatement { Expression: StringLiteral }).Count();
            body.Insert(index, new VariableStatement(VariableKind.Var, [.. names.Select(m => new VariableDeclarator(Id(m), null))]));
        }
    }

    /// <summary>Visits what belongs to a function, but is not in its body.</summary>
    private void VisitDetached(Action visit)
    {
        var wasDetached = _isDetached;
        _isDetached = true;
        _functions++;
        visit();
        _functions--;
        _isDetached = wasDetached;
    }

    private BlockStatement VisitFunction(IList<Parameter> parameters, BlockStatement body)
    {
        VisitDetached(() => RewriteList(parameters));
        var scope = EnterFunction(out var wasDetached);
        body = Ch(body);
        Declare(body.Body, LeaveFunction(scope, wasDetached));
        return body;
    }

    protected override Node VisitFunctionDeclaration(FunctionDeclaration node)
    {
        node.Body = VisitFunction(node.Parameters, node.Body);
        return node;
    }

    protected override Node VisitFunctionExpression(FunctionExpression node)
    {
        node.Body = VisitFunction(node.Parameters, node.Body);
        return node;
    }

    protected override Node VisitArrowFunctionExpression(ArrowFunctionExpression node)
    {
        if (node.Body is BlockStatement body)
        {
            node.Body = VisitFunction(node.Parameters, body);
            return node;
        }

        VisitDetached(() => RewriteList(node.Parameters));
        var scope = EnterFunction(out var wasDetached);
        var value = Ex((Expression)node.Body);
        var names = LeaveFunction(scope, wasDetached);
        node.Body = value;

        if (names.Count > 0)
        {
            var block = At(new BlockStatement([At(new ReturnStatement(value), value)]), value);
            Declare(block.Body, names);
            node.Body = block;
        }

        return node;
    }

    // -- literals --------------------------------------------------------------

    protected override Node Dispatch(Node node)
    {
        switch (node)
        {
            case NumericLiteral number when Lacks(SyntaxFeatures.NumericSeparators) && number.Raw.Contains('_'):
                number.Raw = number.Raw.Replace("_", "");
                return node;
            case BigIntLiteral number:
                if (Lacks(SyntaxFeatures.BigInt))
                {
                    Fail(node, "BigInt literals are");
                }

                number.Raw = number.Raw.Replace("_", "");
                return node;
            case RegExpLiteral expression:
                return LowerRegExp(expression);
            default:
                return base.Dispatch(node);
        }
    }

    /// <summary>
    /// There is no replacement for the syntax of regular expressions. The constructor at least
    /// limits the damage to where it is used, while a literal would make the file invalid.
    /// </summary>
    private Expression LowerRegExp(RegExpLiteral node)
    {
        var end = node.Raw.LastIndexOf('/');
        var (pattern, flags) = (node.Raw[1..end], node.Raw[(end + 1)..]);
        var isUnknown = Lacks(SyntaxFeatures.RegExpIndices) && flags.Contains('d')
            || Lacks(SyntaxFeatures.RegExpSets) && flags.Contains('v')
            || Lacks(SyntaxFeatures.RegExpLookbehind) && (pattern.Contains("(?<=", StringComparison.Ordinal) || pattern.Contains("(?<!", StringComparison.Ordinal))
            || Lacks(SyntaxFeatures.RegExp2018) && (flags.Contains('s') || HasNamedGroup(pattern) || flags.Contains('u') && pattern.Contains("\\p{", StringComparison.OrdinalIgnoreCase))
            || Lacks(SyntaxFeatures.RegExpModifiers) && HasModifiers(pattern);

        return isUnknown ? At(new NewExpression(Id("RegExp"), flags.Length > 0 ? [Text(pattern), Text(flags)] : [Text(pattern)]), node) : node;
    }

    private static bool HasNamedGroup(string pattern)
    {
        for (var i = pattern.IndexOf("(?<", StringComparison.Ordinal); i >= 0; i = pattern.IndexOf("(?<", i + 3, StringComparison.Ordinal))
        {
            if (i + 3 < pattern.Length && pattern[i + 3] is not ('=' or '!'))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasModifiers(string pattern)
    {
        for (var i = pattern.IndexOf("(?", StringComparison.Ordinal); i >= 0; i = pattern.IndexOf("(?", i + 2, StringComparison.Ordinal))
        {
            if (i + 2 < pattern.Length && pattern[i + 2] is 'i' or 'm' or 's' or '-')
            {
                return true;
            }
        }

        return false;
    }

    // -- statements ------------------------------------------------------------

    protected override Node VisitAwaitExpression(AwaitExpression node)
    {
        CheckAwait(node);
        return base.VisitAwaitExpression(node);
    }

    protected override Node VisitForOfStatement(ForOfStatement node)
    {
        if (node.Await)
        {
            CheckAwait(node);
        }

        node.Left = VisitTarget(node.Left);
        node.Right = Ex(node.Right);
        node.Body = St(node.Body);
        return node;
    }

    protected override Node VisitForInStatement(ForInStatement node)
    {
        node.Left = VisitTarget(node.Left);
        node.Right = Ex(node.Right);
        node.Body = St(node.Body);
        return node;
    }

    private void CheckAwait(Node node)
    {
        if (_functions == 0 && Lacks(SyntaxFeatures.TopLevelAwait))
        {
            Fail(node, "An \"await\" outside of a function is");
        }
    }

    protected override Node VisitCatchClause(CatchClause node)
    {
        if (Lacks(SyntaxFeatures.OptionalCatchBinding))
        {
            node.Param ??= Id(CreateName("e"));
        }

        return base.VisitCatchClause(node);
    }

    protected override Node VisitExpressionStatement(ExpressionStatement node)
    {
        node.Expression = VisitUnused(node.Expression);
        return node;
    }

    protected override Node VisitForStatement(ForStatement node)
    {
        node.Init = NdOpt(node.Init);
        node.Test = ExOpt(node.Test);
        node.Update = node.Update is { } update ? VisitUnused(update) : null;
        node.Body = St(node.Body);
        return node;
    }

    // Without the previous value there is less to do.
    private Expression VisitUnused(Expression node)
    {
        if (node is UpdateExpression { Prefix: false } update && FindPrivate(update.Argument) is not null)
        {
            update.Prefix = true;
        }

        return Ex(node);
    }

    // -- operators -------------------------------------------------------------

    protected override Node VisitLogicalExpression(LogicalExpression node)
    {
        base.VisitLogicalExpression(node);

        if (!Lacks(SyntaxFeatures.NullishCoalescing))
        {
            return node;
        }

        // From the innermost one to the outside, as these chains can be long.
        var chain = new List<LogicalExpression>();

        for (Expression current = node; current is LogicalExpression part; current = part.Left)
        {
            chain.Add(part);
        }

        var result = chain[^1].Left;

        for (var i = chain.Count - 1; i >= 0; i--)
        {
            if (chain[i].Operator == TokenKind.QuestionQuestion)
            {
                result = LowerNullish(result, chain[i].Right, chain[i]);
            }
            else
            {
                chain[i].Left = result;
                result = chain[i];
            }
        }

        return result;
    }

    private Expression LowerNullish(Expression left, Expression right, Node origin)
    {
        var again = Capture(left, out var first);
        return At(new ConditionalExpression(new BinaryExpression(TokenKind.ExclamationEquals, first, new NullLiteral()), again(), right), origin);
    }

    protected override Node VisitAssignmentExpression(AssignmentExpression node)
    {
        if (node.Operator == TokenKind.Equals)
        {
            SetName(node.Right, node.Left);

            if (FindPrivate(node.Left) is { } target)
            {
                var member = GetMember(node.Left);
                return At(CreateSet(Ex(member.Object), target, Ex(node.Right)), node);
            }

            node.Left = (Expression)VisitTarget(node.Left);
            node.Right = Ex(node.Right);
            return node;
        }

        TokenKind? logical = node.Operator switch
        {
            TokenKind.QuestionQuestionEquals => TokenKind.QuestionQuestion,
            TokenKind.BarBarEquals => TokenKind.BarBar,
            TokenKind.AmpersandAmpersandEquals => TokenKind.AmpersandAmpersand,
            _ => null,
        };
        var isPrivate = FindPrivate(node.Left) is not null;

        if (!isPrivate && (logical is null || !Lacks(SyntaxFeatures.LogicalAssignment)))
        {
            return base.VisitAssignmentExpression(node);
        }

        SetName(node.Right, node.Left);
        var (read, write) = Split(node.Left, isNested: logical is null);
        var right = Ex(node.Right);

        if (logical is null)
        {
            return At(write(At(new BinaryExpression(GetBinaryOperator(node.Operator), read, right), node)), node);
        }

        var assignment = At(new ParenthesizedExpression(At(write(right), node)), node);
        return logical == TokenKind.QuestionQuestion && Lacks(SyntaxFeatures.NullishCoalescing)
            ? LowerNullish(read, assignment, node)
            : At(new LogicalExpression(logical.Value, read, assignment), node);
    }

    private static TokenKind GetBinaryOperator(TokenKind assignment) => assignment switch
    {
        TokenKind.PlusEquals => TokenKind.Plus,
        TokenKind.MinusEquals => TokenKind.Minus,
        TokenKind.AsteriskEquals => TokenKind.Asterisk,
        TokenKind.AsteriskAsteriskEquals => TokenKind.AsteriskAsterisk,
        TokenKind.SlashEquals => TokenKind.Slash,
        TokenKind.PercentEquals => TokenKind.Percent,
        TokenKind.AmpersandEquals => TokenKind.Ampersand,
        TokenKind.BarEquals => TokenKind.Bar,
        TokenKind.CaretEquals => TokenKind.Caret,
        TokenKind.LessThanLessThanEquals => TokenKind.LessThanLessThan,
        TokenKind.GreaterThanGreaterThanEquals => TokenKind.GreaterThanGreaterThan,
        TokenKind.GreaterThanGreaterThanGreaterThanEquals => TokenKind.GreaterThanGreaterThanGreaterThan,
        _ => throw new NotSupportedException($"The operator '{assignment}' is unknown."),
    };

    /// <summary>Provides the value of an assignment's target and the way to change it, where
    /// what it consists of is only evaluated once.</summary>
    /// <param name="isNested">Whether the value is read as a part of changing it. Only private
    /// members need that.</param>
    private (Expression Read, Func<Expression, Expression> Write) Split(Expression target, bool isNested = false)
    {
        target = Unwrap(target);

        if (target is not MemberExpression member)
        {
            return (target, value => At(Assign(Copy(target) ?? target, value), target));
        }

        if (FindPrivate(member) is { } name)
        {
            var owner = Capture(Ex(member.Object), out var firstOwner);
            return isNested
                ? (At(CreateGet(owner(), name), member), value => CreateSet(firstOwner, name, value))
                : (At(CreateGet(firstOwner, name), member), value => CreateSet(owner(), name, value));
        }

        Func<Expression> obj;

        if (member.Object is SuperExpression)
        {
            obj = () => new SuperExpression();
        }
        else
        {
            obj = Capture(Ex(member.Object), out var first);
            member.Object = first;
        }

        Func<Node> key = () => At(Id(((Identifier)member.Property).Name), member.Property);

        if (member.Property is PrivateIdentifier hidden)
        {
            key = () => At(new PrivateIdentifier(hidden.Name), hidden);
        }
        else if (member.Computed)
        {
            var property = Ex((Expression)member.Property);

            if (property is StringLiteral text)
            {
                key = () => At(Text(text.Value), text);
            }
            else if (property is NumericLiteral number)
            {
                key = () => At(new NumericLiteral(number.Raw), number);
            }
            else
            {
                key = Capture(property, out property);
            }

            member.Property = property;
        }

        return (member, value => At(Assign(At(new MemberExpression(obj(), key(), member.Computed, false), member), value), member));
    }

    protected override Node VisitUpdateExpression(UpdateExpression node)
    {
        if (FindPrivate(node.Argument) is null)
        {
            return base.VisitUpdateExpression(node);
        }

        // Leave it to the operator to tell numbers from others like BigInt.
        var (read, write) = Split(node.Argument, isNested: node.Prefix);
        var current = CreateTemporary();
        var assign = Assign(Id(current), read);

        if (node.Prefix)
        {
            return At(write(new SequenceExpression([assign, new UpdateExpression(node.Operator, Id(current), prefix: true)])), node);
        }

        var previous = CreateTemporary();
        return At(new ParenthesizedExpression(new SequenceExpression(
        [
            assign,
            Assign(Id(previous), new UpdateExpression(node.Operator, Id(current), prefix: false)),
            write(Id(current)),
            Id(previous),
        ])), node);
    }

    protected override Node VisitBinaryExpression(BinaryExpression node)
    {
        base.VisitBinaryExpression(node);

        if (_loweredClasses == 0)
        {
            return node;
        }

        BinaryExpression? parent = null;
        var innermost = node;

        while (innermost.Left is BinaryExpression left)
        {
            (parent, innermost) = (innermost, left);
        }

        if (innermost.Left is not PrivateIdentifier id || FindPrivate(id) is not { } name)
        {
            return node;
        }

        var check = At(Call(Use("has"), Id(name.Store), innermost.Right), innermost);

        if (parent is null)
        {
            return check;
        }

        parent.Left = check;
        return node;
    }

    // -- optional chaining -----------------------------------------------------

    protected override Node VisitMemberExpression(MemberExpression node)
        => NeedsChain(node) ? LowerChain(node, out _) : base.VisitMemberExpression(node);

    protected override Node VisitCallExpression(CallExpression node)
        => NeedsChain(node) ? LowerChain(node, out _) : base.VisitCallExpression(node);

    protected override Node VisitUnaryExpression(UnaryExpression node)
    {
        if (node.Operator == TokenKind.DeleteKeyword && LowersOptional(Unwrap(node.Argument)))
        {
            return LowerChain(Unwrap(node.Argument), out _, deletion: node);
        }

        return base.VisitUnaryExpression(node);
    }

    protected override Node VisitTaggedTemplateExpression(TaggedTemplateExpression node)
    {
        if (FindPrivate(node.Tag) is { } name)
        {
            var receiver = Capture(Ex(GetMember(node.Tag).Object), out var first);
            node.Tag = Call(Member(CreateGet(first, name), "bind"), receiver());
            node.Quasi = Ch(node.Quasi);
            return node;
        }

        return base.VisitTaggedTemplateExpression(node);
    }

    private bool NeedsChain(Expression node)
    {
        if (_loweredClasses > 0)
        {
            return true;
        }

        if (!Lacks(SyntaxFeatures.OptionalChaining))
        {
            return false;
        }

        // The rest of a chain that is known to be without.
        var isPlain = ReferenceEquals(node, _plain) || !HasOptional(node, isCallee: true);
        _plain = isPlain ? GetPrevious(node) : null;
        return !isPlain;
    }

    private static Expression? GetPrevious(Expression node) => node switch
    {
        MemberExpression member => member.Object,
        CallExpression call => call.Callee,
        _ => null,
    };

    /// <param name="isCallee">Whether to consider <c>(a?.b)()</c>, too, which is a chain
    /// that has ended but still matters for the call.</param>
    private static bool HasOptional(Expression? node, bool isCallee = false)
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(static m => HasOptional(m.node, m.isCallee), (node, isCallee));
        }

        for (; node is not null; node = GetPrevious(node))
        {
            if (isCallee && node is CallExpression { Callee: ParenthesizedExpression inner } && Unwrap(inner) is MemberExpression member && HasOptional(member))
            {
                return true;
            }

            if (node is MemberExpression { Optional: true } or CallExpression { Optional: true })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Tells whether a chain has something optional that has to go. This is also the
    /// case if the target knows it, but a private member does not remain one.</summary>
    private bool LowersOptional(Expression chain)
    {
        if (!HasOptional(chain))
        {
            return false;
        }

        var isLowered = Lacks(SyntaxFeatures.OptionalChaining);

        for (Expression? node = chain; node is not null && !isLowered; node = GetPrevious(node))
        {
            isLowered = IsPrivate(node);
        }

        return isLowered;
    }

    private static Expression Unwrap(Expression node)
    {
        while (node is ParenthesizedExpression inner)
        {
            node = inner.Expression;
        }

        return node;
    }

    /// <summary>
    /// Lowers a chain of members and calls at once: <c>a?.b.c()</c> ends as soon as <c>a</c> is
    /// missing, and calls get what the function was taken from. The latter includes functions
    /// that are private.
    /// </summary>
    /// <param name="receiver">What the last member of the chain was taken from, if this was
    /// asked for by <paramref name="isCallee"/>.</param>
    private Expression LowerChain(Expression node, out Func<Expression>? receiver, UnaryExpression? deletion = null, bool isCallee = false)
    {
        if (StackGuard.IsLow)
        {
            (var result, receiver) = StackGuard.Continue(static m => (m.self.LowerChain(m.node, out var from, m.deletion, m.isCallee), from), (self: this, node, deletion, isCallee));
            return result;
        }

        var links = new List<Expression>();
        var lowersOptional = LowersOptional(node);
        var current = node;

        while (GetPrevious(current) is { } previous)
        {
            links.Add(current);
            current = previous;
        }

        receiver = null;
        Expression? tests = null;

        // `(a?.b)()` ends the chain, but still calls `b` as a method.
        if (links.Count > 0 && links[^1] is CallExpression && current is ParenthesizedExpression && Unwrap(current) is MemberExpression inner
            && (LowersOptional(inner) || FindPrivate(inner) is not null))
        {
            current = LowerChain(inner, out receiver, isCallee: true);
        }
        else
        {
            current = Ex(current);
        }

        for (var i = links.Count - 1; i >= 0; i--)
        {
            if (links[i] is MemberExpression member)
            {
                if (member.Optional && lowersOptional)
                {
                    AddTest(ref current);
                    member.Optional = false;
                }

                member.Object = GetValue(current);

                if (member.Computed)
                {
                    member.Property = Nd(member.Property);
                }

                current = member;
                continue;
            }

            var call = (CallExpression)links[i];
            var isOptional = call.Optional && lowersOptional;

            if (current is MemberExpression callee && receiver is null && (isOptional || IsPrivate(callee)))
            {
                if (callee.Object is SuperExpression)
                {
                    receiver = () => new ThisExpression();
                }
                else
                {
                    receiver = Capture(callee.Object, out var first);
                    callee.Object = first;
                }

                current = GetValue(callee);
            }

            if (isOptional)
            {
                AddTest(ref current);
                call.Optional = false;
            }

            RewriteList(call.Arguments);

            if (receiver is not null)
            {
                call.Callee = At(new MemberExpression(current, Id("call"), false, call.Optional), current);
                call.Optional = false;
                call.Arguments.Insert(0, receiver());
                receiver = null;
            }
            else
            {
                // Only a direct call has access to the local variables.
                call.Callee = isOptional && current is Identifier { Name: "eval" } ? new ParenthesizedExpression(new SequenceExpression([new NumericLiteral("0"), current])) : current;
            }

            current = call;
        }

        if (isCallee && current is MemberExpression last)
        {
            if (last.Object is SuperExpression)
            {
                receiver = () => new ThisExpression();
            }
            else
            {
                receiver = Capture(last.Object, out var first);
                last.Object = first;
            }
        }

        current = GetValue(current);

        if (deletion is not null)
        {
            deletion.Argument = current;
            current = deletion;
        }

        return tests is null
            ? current
            : At(new ConditionalExpression(tests, deletion is null ? Undefined() : new BooleanLiteral(true), current), node);

        void AddTest(ref Expression value)
        {
            var again = Capture(GetValue(value), out var first);
            var test = new BinaryExpression(TokenKind.EqualsEquals, first, new NullLiteral());
            tests = tests is null ? test : new LogicalExpression(TokenKind.BarBar, tests, test);
            value = again();
        }
    }
}
