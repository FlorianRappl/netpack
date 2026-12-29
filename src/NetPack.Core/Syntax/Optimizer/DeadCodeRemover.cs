namespace NetPack.Syntax.Optimizer;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NetPack.Syntax.Ast;

/// <summary>
/// Removes code that never runs: the branches of a condition that is decided by a literal
/// (<c>if (false)</c>, <c>?:</c>, <c>&amp;&amp;</c>, <c>||</c>, <c>??</c>), and what
/// follows a <c>return</c>, <c>throw</c>, <c>break</c>, or <c>continue</c>.
///
/// This runs before the dependencies of a module are collected, so whatever only the
/// removed code refers to does not become a part of the build. What a declaration means
/// for the code around it stays: <c>var</c> and functions are hoisted out of code that
/// is never reached.
/// </summary>
internal sealed class DeadCodeRemover : AstRewriter
{
    // In strict code a function belongs to the block it is in. Otherwise there is also a
    // variable for it in the function around.
    private bool _isStrict;

    public static void Remove(SourceFile ast)
    {
        var isModule = ast.Body.Any(m => m is ImportDeclaration or ExportNamedDeclaration or ExportDefaultDeclaration or ExportAllDeclaration);
        var remover = new DeadCodeRemover { _isStrict = isModule || IsStrict(ast.Body) };
        remover.RewriteList(ast.Body);
        // There is no `return` in an ES module, and its exports exist in any case.
        ast.Body = isModule ? Flatten(ast.Body) : remover.Prune(ast.Body);
    }

    // -- conditions ------------------------------------------------------------

    /// <summary>Tells which way a condition goes, if that is known without running it.</summary>
    private static bool? Decide(Expression node) => StackGuard.IsLow ? StackGuard.Continue(static m => Decide(m), node) : node switch
    {
        ParenthesizedExpression group => Decide(group.Expression),
        BooleanLiteral value => value.Value,
        StringLiteral text => text.Value.Length > 0,
        TemplateLiteral { Expressions.Count: 0, Quasis: [var text] } => text.Cooked.Length > 0,
        NumericLiteral number => IsNonZero(number.Raw),
        NullLiteral => false,
        FunctionExpression or ArrowFunctionExpression or ObjectExpression or ArrayExpression or RegExpLiteral => true,
        UnaryExpression { Operator: TokenKind.VoidKeyword } => false,
        UnaryExpression { Operator: TokenKind.Exclamation } negation => !Decide(negation.Argument),
        LogicalExpression logical => Decide(logical),
        BinaryExpression comparison => Compare(comparison),
        _ => null,
    };

    // Goes along the left side instead of using the stack, as such a chain can be long.
    private static bool? Decide(LogicalExpression node)
    {
        var spine = new Stack<LogicalExpression>();
        Expression current = node;

        while (current is LogicalExpression logical)
        {
            spine.Push(logical);
            current = logical.Left;
        }

        var result = Decide(current);

        while (spine.TryPop(out var logical))
        {
            result = (logical.Operator, result, Decide(logical.Right)) switch
            {
                (TokenKind.AmpersandAmpersand, false, _) or (TokenKind.AmpersandAmpersand, _, false) => false,
                (TokenKind.AmpersandAmpersand, true, true) => true,
                (TokenKind.BarBar, true, _) or (TokenKind.BarBar, _, true) => true,
                (TokenKind.BarBar, false, false) => false,
                _ => null,
            };
        }

        return result;
    }

    private static bool? IsNonZero(string raw)
    {
        var text = raw.Replace("_", "");

        if (text.Length > 2 && text[0] == '0' && char.IsAsciiLetter(text[1]) && text[1] is not ('e' or 'E'))
        {
            return text.AsSpan(2).ContainsAnyExcept('0');
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value != 0 : null;
    }

    private static bool? Compare(BinaryExpression node)
    {
        bool? isNegated = node.Operator switch
        {
            TokenKind.EqualsEquals or TokenKind.EqualsEqualsEquals => false,
            TokenKind.ExclamationEquals or TokenKind.ExclamationEqualsEquals => true,
            _ => null,
        };

        bool? isEqual = (Unwrap(node.Left), Unwrap(node.Right)) switch
        {
            (StringLiteral a, StringLiteral b) => a.Value == b.Value,
            (BooleanLiteral a, BooleanLiteral b) => a.Value == b.Value,
            (NumericLiteral a, NumericLiteral b) when a.Raw == b.Raw => true,
            (NullLiteral, NullLiteral) => true,
            _ => null,
        };

        return isNegated is null || isEqual is null ? null : isEqual != isNegated;
    }

    private static Expression Unwrap(Expression node)
    {
        while (node is ParenthesizedExpression group)
        {
            node = group.Expression;
        }

        return node;
    }

    protected override Node VisitIfStatement(IfStatement node)
    {
        // Decided up front, so that the time for what is dropped is saved.
        node.Test = Ex(node.Test);

        if (Decide(node.Test) is not { } isTrue)
        {
            node.Consequent = St(node.Consequent);
            node.Alternate = StOpt(node.Alternate);
            return node;
        }

        var (kept, dropped) = isTrue ? (node.Consequent, node.Alternate) : (node.Alternate, node.Consequent);
        var body = new List<Statement>();

        if (!TreeShaker.IsPure(node.Test))
        {
            // e.g. `if (check() && false)`
            body.Add(At(new ExpressionStatement(node.Test), node.Test));
        }

        if (dropped is not null)
        {
            AddHoisted([dropped], body);
        }

        if (kept is not null && St(kept) is var rest and not EmptyStatement)
        {
            body.Add(rest);
        }

        return body switch
        {
            [] => At(new EmptyStatement(), node),
            // A function needs the block if it is in the place of a statement.
            [not Declaration] => body[0],
            _ => At(new BlockStatement(body), node),
        };
    }

    protected override Node VisitConditionalExpression(ConditionalExpression node)
    {
        node.Test = Ex(node.Test);

        if (Decide(node.Test) is not { } isTrue)
        {
            node.Consequent = Ex(node.Consequent);
            node.Alternate = Ex(node.Alternate);
            return node;
        }

        return Continue(node.Test, Ex(isTrue ? node.Consequent : node.Alternate), node);
    }

    protected override Node VisitLogicalExpression(LogicalExpression node)
    {
        var spine = new Stack<LogicalExpression>();
        Expression current = node;

        while (current is LogicalExpression logical)
        {
            spine.Push(logical);
            current = logical.Left;
        }

        current = Ex(current);
        // Looking at the whole left side each time would take too long for a long chain.
        var isTrue = Decide(current);
        var isNullish = IsNullish(current);

        while (spine.TryPop(out var logical))
        {
            bool? isDone = logical.Operator switch
            {
                TokenKind.AmpersandAmpersand => !isTrue,
                TokenKind.BarBar => isTrue,
                _ => !isNullish,
            };

            if (isDone == true)
            {
                continue;
            }

            var right = Ex(logical.Right);

            if (isDone == false)
            {
                current = Continue(current, right, logical);
                isTrue = Decide(right);
                isNullish = IsNullish(right);
                continue;
            }

            logical.Left = current;
            logical.Right = right;
            current = logical;
            isNullish = null;
            isTrue = (logical.Operator, Decide(right)) switch
            {
                (TokenKind.AmpersandAmpersand, false) => false,
                (TokenKind.BarBar, true) => true,
                _ => null,
            };
        }

        return current;
    }

    private static bool? IsNullish(Expression node) => Unwrap(node) switch
    {
        NullLiteral or UnaryExpression { Operator: TokenKind.VoidKeyword } => true,
        BooleanLiteral or StringLiteral or NumericLiteral => false,
        _ => null,
    };

    /// <summary>Provides the value of an expression that is evaluated after another one,
    /// which is only of interest if it does something.</summary>
    private static Expression Continue(Expression first, Expression value, Node origin)
        => TreeShaker.IsPure(first) ? value : At(new SequenceExpression([first, value]), origin);

    protected override Node VisitExpressionStatement(ExpressionStatement node)
    {
        var before = node.Expression;
        node.Expression = Ex(before);
        // `false && a()` is `false`. A text that remains must not become a directive either.
        return node.Expression != before && Unwrap(node.Expression) is BooleanLiteral or StringLiteral or NumericLiteral or NullLiteral
            ? At(new EmptyStatement(), node)
            : node;
    }

    // -- where it matters how a value is obtained ------------------------------------

    // `(true && a.log)()` calls the function without `a` as its `this`.
    private Expression ExValue(Expression node)
    {
        var isReference = IsReference(node);
        var result = Ex(node);
        return !isReference && IsReference(result)
            ? new ParenthesizedExpression(At(new SequenceExpression([new NumericLiteral("0"), result]), node))
            : result;
    }

    private static bool IsReference(Expression node) => Unwrap(node) is MemberExpression or Identifier;

    protected override Node VisitCallExpression(CallExpression node)
    {
        node.Callee = ExValue(node.Callee);
        RewriteList(node.Arguments);
        return node;
    }

    protected override Node VisitTaggedTemplateExpression(TaggedTemplateExpression node)
    {
        node.Tag = ExValue(node.Tag);
        node.Quasi = Ch(node.Quasi);
        return node;
    }

    protected override Node VisitUnaryExpression(UnaryExpression node)
    {
        node.Argument = node.Operator is TokenKind.DeleteKeyword or TokenKind.TypeOfKeyword ? ExValue(node.Argument) : Ex(node.Argument);
        return node;
    }

    // -- code that is not reached ------------------------------------------------

    protected override Node VisitBlockStatement(BlockStatement node)
    {
        RewriteList(node.Body);
        node.Body = Prune(node.Body);
        return node;
    }

    protected override Node VisitStaticBlock(StaticBlock node)
    {
        RewriteList(node.Body);
        node.Body = Prune(node.Body);
        return node;
    }

    protected override Node VisitSwitchCase(SwitchCase node)
    {
        node.Test = ExOpt(node.Test);
        RewriteList(node.Body);
        // All cases have one scope in common.
        node.Body = Prune(node.Body, isShared: true);
        return node;
    }

    /// <summary>Tells whether the statement behind the given one is out of reach.</summary>
    private static bool IsEnd(Statement node) => StackGuard.IsLow ? StackGuard.Continue(IsEnd, node) : node switch
    {
        ReturnStatement or ThrowStatement or BreakStatement or ContinueStatement => true,
        BlockStatement block => block.Body.Any(IsEnd),
        IfStatement { Alternate: { } alternate } choice => IsEnd(choice.Consequent) && IsEnd(alternate),
        _ => false,
    };

    private IList<Statement> Prune(IList<Statement> body, bool isShared = false)
    {
        body = Flatten(body);
        var count = 0;

        while (count < body.Count && !IsEnd(body[count]))
        {
            count++;
        }

        if (++count >= body.Count)
        {
            return body;
        }

        var kept = body.Take(count).ToList();
        var dropped = body.Skip(count).Where(m => m is not FunctionDeclaration).ToList();
        // They can be called from above.
        kept.AddRange(body.Skip(count).OfType<FunctionDeclaration>());
        var names = LexicalNames(dropped);

        if (names.Count > 0)
        {
            // Without its declaration, the name would refer to something further outside.
            var used = isShared ? names : kept.SelectMany(m => ReferenceCollector.Collect(m, names)).ToHashSet(StringComparer.Ordinal);

            if (used.Count > 0)
            {
                kept.Add(Declare(VariableKind.Let, names.Where(used.Contains)));
            }
        }

        AddHoisted(dropped, kept);
        return kept;
    }

    private static HashSet<string> LexicalNames(IEnumerable<Statement> body)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var statement in body)
        {
            if (statement is VariableStatement { DeclarationKind: not VariableKind.Var } variable)
            {
                foreach (var declarator in variable.Declarations)
                {
                    BindingNames.Collect(declarator.Id, names);
                }
            }
            else if (statement is ClassDeclaration { Id: { } id })
            {
                names.Add(id.Name);
            }
        }

        return names;
    }

    /// <summary>Removes what is left of statements that have been dropped, and the braces around
    /// those that remained.</summary>
    private static IList<Statement> Flatten(IList<Statement> body)
        => body.Any(m => m is EmptyStatement || IsPlainBlock(m)) ? [.. body.SelectMany(GetStatements)] : body;

    private static IEnumerable<Statement> GetStatements(Statement node)
        => node is EmptyStatement ? [] : IsPlainBlock(node) ? ((BlockStatement)node).Body : [node];

    // A block that is no scope for anything. The text at its beginning is no directive.
    private static bool IsPlainBlock(Statement node) => node is BlockStatement block
        && block.Body.All(m => m is not Declaration or VariableStatement { DeclarationKind: VariableKind.Var })
        && block.Body.FirstOrDefault() is not ExpressionStatement { Expression: StringLiteral };

    /// <summary>Adds what remains of code that does not run: the variables it declares for the
    /// function as a whole.</summary>
    private void AddHoisted(IList<Statement> dropped, List<Statement> target)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        VarCollector.Collect(dropped, names);

        if (names.Count > 0)
        {
            target.Add(Declare(VariableKind.Var, names));
        }

        if (!_isStrict && FunctionCollector.Collect(dropped) is { Count: > 0 } functions)
        {
            // Whether there is a variable for a function depends on all scopes around, so
            // leave that to the engine.
            target.Add(new IfStatement(new BooleanLiteral(false), new BlockStatement(functions), null));
        }
    }

    private static VariableStatement Declare(VariableKind kind, IEnumerable<string> names)
        => new(kind, [.. names.Select(m => new VariableDeclarator(new Identifier(m), null))]);

    /// <summary>Finds the functions that are declared in blocks, without what they do.</summary>
    private sealed class FunctionCollector : AstRewriter
    {
        private readonly Dictionary<string, Statement> _functions = new(StringComparer.Ordinal);

        public static List<Statement> Collect(IList<Statement> body)
        {
            var collector = new FunctionCollector();

            foreach (var statement in body)
            {
                collector.Visit(statement);
            }

            return [.. collector._functions.Values];
        }

        protected override Node Dispatch(Node node)
        {
            // It is only like that for ordinary functions.
            if (node is FunctionDeclaration { Id: { } id, Async: false, Generator: false })
            {
                _functions.TryAdd(id.Name, new FunctionDeclaration(new Identifier(id.Name), [], new BlockStatement([]), false, false));
            }

            return node is Expression or Declaration ? node : base.Dispatch(node);
        }
    }

    // -- strict code -------------------------------------------------------------

    private static bool IsStrict(IList<Statement> body)
        => body.TakeWhile(m => m is ExpressionStatement { Expression: StringLiteral }).Any(m => m is ExpressionStatement { Expression: StringLiteral { Value: "use strict" } });

    private Node InStrict(bool isStrict, Func<Node> visit)
    {
        var before = _isStrict;
        _isStrict |= isStrict;
        var result = visit();
        _isStrict = before;
        return result;
    }

    protected override Node VisitFunctionDeclaration(FunctionDeclaration node) => InStrict(IsStrict(node.Body.Body), () => base.VisitFunctionDeclaration(node));

    protected override Node VisitFunctionExpression(FunctionExpression node) => InStrict(IsStrict(node.Body.Body), () => base.VisitFunctionExpression(node));

    protected override Node VisitArrowFunctionExpression(ArrowFunctionExpression node)
        => InStrict(node.Body is BlockStatement block && IsStrict(block.Body), () => base.VisitArrowFunctionExpression(node));

    protected override Node VisitClassDeclaration(ClassDeclaration node) => InStrict(true, () => base.VisitClassDeclaration(node));

    protected override Node VisitClassExpression(ClassExpression node) => InStrict(true, () => base.VisitClassExpression(node));

    private static T At<T>(T node, Node origin) where T : Node
    {
        (node.Start, node.End) = (origin.Start, origin.End);
        return node;
    }
}
