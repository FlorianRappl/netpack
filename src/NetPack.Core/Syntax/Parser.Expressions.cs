namespace NetPack.Syntax;

using System.Collections.Generic;
using NetPack.Syntax.Ast;

public sealed partial class Parser
{
    // Disables the `in` operator while parsing a for-statement initializer so
    // that `for (x in y)` is recognized as a for-in head, not a comparison.
    private bool _noIn;

    // Set when the next expression is the first branch of a conditional, where the
    // colon after `(b)` in `a ? (b) : c => d` does not introduce a return type.
    private bool _inConsequent;

    // The parameters with an accessibility modifier of the list that was read last.
    private List<string>? _parameterProperties;

    // -- expression entry points ------------------------------------------

    private Expression ParseExpression()
    {
        var expr = ParseAssignment();
        if (Check(TokenKind.Comma))
        {
            var list = new List<Expression> { expr };
            while (Match(TokenKind.Comma))
            {
                list.Add(ParseAssignment());
            }
            return new SequenceExpression(list) { Start = expr.Start, End = list[^1].End };
        }
        return expr;
    }

    private Expression ParseAssignment()
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(ParseAssignment);
        }

        if (Check(TokenKind.YieldKeyword))
        {
            return ParseYield();
        }

        var inConsequent = _inConsequent;
        _inConsequent = false;
        var (isArrow, async) = DetectArrow(out var hasReturnType);
        if (isArrow && inConsequent && hasReturnType)
        {
            // Only an arrow function if there is still a colon left for the conditional.
            var state = _tokenizer.Snapshot();
            var current = _current;
            var errors = _diagnostics.Count;
            var arrow = ParseArrowFunction(async);

            if (Check(TokenKind.Colon))
            {
                return arrow;
            }

            _tokenizer.Reset(state);
            _current = current;
            _diagnostics.RemoveRange(errors, _diagnostics.Count - errors);
        }
        else if (isArrow)
        {
            return ParseArrowFunction(async);
        }

        var left = ParseConditional();

        if (IsAssignmentOperator(_current.Kind))
        {
            var op = _current.Kind;
            Advance();
            var right = ParseAssignment();
            return new AssignmentExpression(op, left, right) { Start = left.Start, End = right.End };
        }

        return left;
    }

    private static bool IsAssignmentOperator(TokenKind kind) => kind switch
    {
        TokenKind.Equals or TokenKind.PlusEquals or TokenKind.MinusEquals
            or TokenKind.AsteriskEquals or TokenKind.AsteriskAsteriskEquals
            or TokenKind.SlashEquals or TokenKind.PercentEquals
            or TokenKind.LessThanLessThanEquals or TokenKind.GreaterThanGreaterThanEquals
            or TokenKind.GreaterThanGreaterThanGreaterThanEquals or TokenKind.AmpersandEquals
            or TokenKind.BarEquals or TokenKind.CaretEquals or TokenKind.AmpersandAmpersandEquals
            or TokenKind.BarBarEquals or TokenKind.QuestionQuestionEquals => true,
        _ => false,
    };

    private Expression ParseConditional()
    {
        var test = ParseBinary(0);
        if (Match(TokenKind.Question))
        {
            var outerNoIn = _noIn;
            _noIn = false;
            _inConsequent = _options.TypeScript;
            var consequent = ParseAssignment();
            _inConsequent = false;
            _noIn = outerNoIn;
            Expect(TokenKind.Colon, "':'");
            var alternate = ParseAssignment();
            return new ConditionalExpression(test, consequent, alternate) { Start = test.Start, End = alternate.End };
        }
        return test;
    }

    private int GetBinaryPrecedence(TokenKind kind) => kind switch
    {
        TokenKind.QuestionQuestion => 1,
        TokenKind.BarBar => 2,
        TokenKind.AmpersandAmpersand => 3,
        TokenKind.Bar => 4,
        TokenKind.Caret => 5,
        TokenKind.Ampersand => 6,
        TokenKind.EqualsEquals or TokenKind.ExclamationEquals
            or TokenKind.EqualsEqualsEquals or TokenKind.ExclamationEqualsEquals => 7,
        TokenKind.LessThan or TokenKind.GreaterThan or TokenKind.LessThanEquals
            or TokenKind.GreaterThanEquals or TokenKind.InstanceOfKeyword => 8,
        TokenKind.InKeyword => _noIn ? 0 : 8,
        TokenKind.LessThanLessThan or TokenKind.GreaterThanGreaterThan
            or TokenKind.GreaterThanGreaterThanGreaterThan => 9,
        TokenKind.Plus or TokenKind.Minus => 10,
        TokenKind.Asterisk or TokenKind.Slash or TokenKind.Percent => 11,
        TokenKind.AsteriskAsterisk => 12,
        _ => 0,
    };

    private static bool IsLogical(TokenKind kind)
        => kind is TokenKind.AmpersandAmpersand or TokenKind.BarBar or TokenKind.QuestionQuestion;

    private Expression ParseBinary(int minPrecedence)
    {
        var left = ParseUnary();

        while (true)
        {
            while (TrySkipAsExpression())
            {
                // `expr as T` / `expr satisfies T` — type erased, operand kept.
            }

            var kind = _current.Kind;
            var precedence = GetBinaryPrecedence(kind);
            if (precedence == 0 || precedence <= minPrecedence)
            {
                break;
            }

            Advance();
            // `**` is right-associative; everything else is left-associative.
            var nextMin = kind == TokenKind.AsteriskAsterisk ? precedence - 1 : precedence;
            // Only `**` closes a recursion, the others end with the highest precedence.
            var right = kind == TokenKind.AsteriskAsterisk && StackGuard.IsLow
                ? StackGuard.Continue(static m => m.self.ParseBinary(m.nextMin), (self: this, nextMin))
                : ParseBinary(nextMin);
            left = IsLogical(kind)
                ? new LogicalExpression(kind, left, right) { Start = left.Start, End = right.End }
                : new BinaryExpression(kind, left, right) { Start = left.Start, End = right.End };
        }

        return left;
    }

    private Expression ParseUnary()
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(ParseUnary);
        }

        var token = _current;
        switch (token.Kind)
        {
            case TokenKind.AwaitKeyword when IsExpressionStart(Peek().Kind):
            {
                Advance();
                var arg = ParseUnary();
                return new AwaitExpression(arg) { Start = token.Start, End = arg.End };
            }
            case TokenKind.Plus:
            case TokenKind.Minus:
            case TokenKind.Tilde:
            case TokenKind.Exclamation:
            case TokenKind.TypeOfKeyword:
            case TokenKind.VoidKeyword:
            case TokenKind.DeleteKeyword:
            {
                Advance();
                var arg = ParseUnary();
                return new UnaryExpression(token.Kind, arg) { Start = token.Start, End = arg.End };
            }
            case TokenKind.PlusPlus:
            case TokenKind.MinusMinus:
            {
                Advance();
                var arg = ParseUnary();
                return new UpdateExpression(token.Kind, arg, prefix: true) { Start = token.Start, End = arg.End };
            }
            case TokenKind.LessThan when _options.TypeScript && !_options.Jsx:
            {
                // TypeScript type assertion `<T>expr` (not valid in .tsx).
                SkipTypeArguments();
                return ParseUnary();
            }
            default:
                return ParsePostfix();
        }
    }

    private Expression ParsePostfix()
    {
        var expr = ParseLeftHandSide();
        if ((Check(TokenKind.PlusPlus) || Check(TokenKind.MinusMinus)) && !_current.PrecededByNewLine)
        {
            var op = _current.Kind;
            var end = _current.End;
            Advance();
            expr = new UpdateExpression(op, expr, prefix: false) { Start = expr.Start, End = end };
        }
        return expr;
    }

    private Expression ParseLeftHandSide()
    {
        var isPure = (_current.Flags & TokenFlags.PureAnnotation) != 0;
        var expr = ParseCallMemberChain(ParsePrimary());

        if (isPure)
        {
            // It is about the last call of `/*@__PURE__*/ a.b().c()`, which includes the others.
            switch (expr)
            {
                case CallExpression call:
                    call.IsPure = true;
                    break;
                case NewExpression creation:
                    creation.IsPure = true;
                    break;
            }
        }

        return expr;
    }

    // `@a [b]() {}` is a decorator for a method with a computed name.
    private Expression ParseDecoratorExpression() => ParseCallMemberChain(ParsePrimary(), isDecorator: true);

    private Expression ParseCallMemberChain(Expression expr, bool isDecorator = false)
    {
        while (true)
        {
            if (Check(TokenKind.Dot))
            {
                Advance();
                var property = ParseMemberName();
                expr = new MemberExpression(expr, property, computed: false, optional: false) { Start = expr.Start, End = property.End };
            }
            else if (Check(TokenKind.QuestionDot))
            {
                Advance();
                SkipTypeArguments(); // `f?.<T>(x)`
                if (Check(TokenKind.OpenParen))
                {
                    var (args, end) = ParseArguments();
                    expr = new CallExpression(expr, args, optional: true) { Start = expr.Start, End = end };
                }
                else if (Check(TokenKind.OpenBracket))
                {
                    Advance();
                    var index = ParseNested();
                    var end = _current.End;
                    Expect(TokenKind.CloseBracket, "']'");
                    expr = new MemberExpression(expr, index, computed: true, optional: true) { Start = expr.Start, End = end };
                }
                else
                {
                    var property = ParseMemberName();
                    expr = new MemberExpression(expr, property, computed: false, optional: true) { Start = expr.Start, End = property.End };
                }
            }
            else if (Check(TokenKind.OpenBracket) && !isDecorator)
            {
                Advance();
                var index = ParseNested();
                var end = _current.End;
                Expect(TokenKind.CloseBracket, "']'");
                expr = new MemberExpression(expr, index, computed: true, optional: false) { Start = expr.Start, End = end };
            }
            else if (Check(TokenKind.OpenParen))
            {
                var (args, end) = ParseArguments();
                expr = new CallExpression(expr, args, optional: false) { Start = expr.Start, End = end };
            }
            else if (Check(TokenKind.NoSubstitutionTemplate) || Check(TokenKind.TemplateHead))
            {
                var quasi = ParseTemplateLiteral(tagged: true);
                expr = new TaggedTemplateExpression(expr, quasi) { Start = expr.Start, End = quasi.End };
            }
            else if (_options.TypeScript && Check(TokenKind.Exclamation) && !_current.PrecededByNewLine)
            {
                // Non-null assertion `expr!` — erased.
                SkipNonNullAssertion();
            }
            else if (_options.TypeScript && Check(TokenKind.LessThan))
            {
                if (!TryTakeCallTypeArguments())
                {
                    break;
                }
                if (Check(TokenKind.OpenParen))
                {
                    var (args, end) = ParseArguments();
                    expr = new CallExpression(expr, args, optional: false) { Start = expr.Start, End = end };
                }
                else if (Check(TokenKind.NoSubstitutionTemplate) || Check(TokenKind.TemplateHead))
                {
                    var quasi = ParseTemplateLiteral(tagged: true);
                    expr = new TaggedTemplateExpression(expr, quasi) { Start = expr.Start, End = quasi.End };
                }
                else
                {
                    break;
                }
            }
            else
            {
                break;
            }
        }
        return expr;
    }

    /// <summary>Parses an expression within brackets, where <c>in</c> is an operator
    /// even if the brackets are part of the head of a <c>for</c> statement.</summary>
    private Expression ParseNested()
    {
        var outerNoIn = _noIn;
        _noIn = false;
        var expression = ParseExpression();
        _noIn = outerNoIn;
        return expression;
    }

    private Node ParseMemberName()
    {
        if (Check(TokenKind.PrivateIdentifier))
        {
            var token = _current;
            Advance();
            return new PrivateIdentifier(token.Value ?? "#") { Start = token.Start, End = token.End };
        }
        var name = CurrentText();
        var t = _current;
        Advance();
        return new Identifier(name) { Start = t.Start, End = t.End };
    }

    private (List<Expression> Arguments, int End) ParseArguments()
    {
        Expect(TokenKind.OpenParen, "'('");
        var outerNoIn = _noIn;
        _noIn = false;
        var list = new List<Expression>();
        while (!Check(TokenKind.CloseParen) && !Check(TokenKind.EndOfFile))
        {
            if (Check(TokenKind.DotDotDot))
            {
                var start = _current.Start;
                Advance();
                var arg = ParseAssignment();
                list.Add(new SpreadElement(arg) { Start = start, End = arg.End });
            }
            else
            {
                list.Add(ParseAssignment());
            }
            if (!Match(TokenKind.Comma))
            {
                break;
            }
        }
        _noIn = outerNoIn;
        var end = _current.End;
        Expect(TokenKind.CloseParen, "')'");
        return (list, end);
    }

    // -- primary -----------------------------------------------------------

    private Expression ParsePrimary()
    {
        var token = _current;
        switch (token.Kind)
        {
            case TokenKind.NumericLiteral:
                Advance();
                return new NumericLiteral(token.Value ?? _tokenizer.GetText(token)) { Start = token.Start, End = token.End };
            case TokenKind.BigIntLiteral:
                Advance();
                return new BigIntLiteral(token.Value ?? _tokenizer.GetText(token)) { Start = token.Start, End = token.End };
            case TokenKind.StringLiteral:
                Advance();
                return MakeStringLiteral(token);
            case TokenKind.RegExpLiteral:
                token = _current;
                Advance();
                return new RegExpLiteral(_tokenizer.GetText(token)) { Start = token.Start, End = token.End };
            case TokenKind.Slash:
            case TokenKind.SlashEquals:
                // The tokenizer guesses from the previous token, which is not enough for
                // `if (x) /re/.test(y)`. Here only a regular expression is possible.
                _current = _tokenizer.ReScanAsRegex(token);
                goto case TokenKind.RegExpLiteral;
            case TokenKind.PrivateIdentifier:
                Advance(); // `#x in obj`
                return new PrivateIdentifier(token.Value ?? "#") { Start = token.Start, End = token.End };
            case TokenKind.TrueKeyword:
            case TokenKind.FalseKeyword:
                Advance();
                return new BooleanLiteral(token.Kind == TokenKind.TrueKeyword) { Start = token.Start, End = token.End };
            case TokenKind.NullKeyword:
                Advance();
                return new NullLiteral { Start = token.Start, End = token.End };
            case TokenKind.ThisKeyword:
                Advance();
                return new ThisExpression { Start = token.Start, End = token.End };
            case TokenKind.SuperKeyword:
                Advance();
                return new SuperExpression { Start = token.Start, End = token.End };
            case TokenKind.NoSubstitutionTemplate:
            case TokenKind.TemplateHead:
                return ParseTemplateLiteral();
            case TokenKind.OpenBracket:
                return ParseArrayExpression();
            case TokenKind.OpenBrace:
                return ParseObjectExpression();
            case TokenKind.OpenParen:
                return ParseParenthesized();
            case TokenKind.FunctionKeyword:
                return ParseFunctionExpression(async: false);
            case TokenKind.ClassKeyword:
                return ParseClassExpression();
            case TokenKind.At:
            {
                var decorators = ParseDecorators();
                var decorated = (ClassExpression)ParseClassExpression();
                decorated.Decorators = decorators;
                return decorated;
            }
            case TokenKind.NewKeyword:
                return ParseNew();
            case TokenKind.ImportKeyword:
                return ParseImportExpression();
            case TokenKind.AsyncKeyword:
                if (Peek() is { Kind: TokenKind.FunctionKeyword, PrecededByNewLine: false })
                {
                    Advance();
                    return ParseFunctionExpression(async: true);
                }
                Advance();
                return new Identifier(token.Value ?? "async") { Start = token.Start, End = token.End };
            case TokenKind.LessThan when _options.Jsx:
                return ParseJsxElementOrFragment();
            default:
                if (Keywords.IsIdentifierName(token.Kind))
                {
                    Advance();
                    return new Identifier(token.Value ?? _tokenizer.GetText(token)) { Start = token.Start, End = token.End };
                }
                Error($"Unexpected token '{_tokenizer.GetText(token)}'.");
                Advance();
                return new Identifier(string.Empty) { Start = token.Start, End = token.End };
        }
    }

    private Expression ParseImportExpression()
    {
        var token = _current;
        Advance(); // consume 'import'
        if (Check(TokenKind.Dot))
        {
            Advance();
            var prop = ParseIdentifierName();
            return new MetaProperty("import", prop.Name) { Start = token.Start, End = prop.End };
        }
        Expect(TokenKind.OpenParen, "'('");
        var source = ParseAssignment();
        Expression? options = null;
        if (Match(TokenKind.Comma) && !Check(TokenKind.CloseParen))
        {
            options = ParseAssignment();
            Match(TokenKind.Comma);
        }
        var end = _current.End;
        Expect(TokenKind.CloseParen, "')'");
        return new ImportExpression(source, options) { Start = token.Start, End = end };
    }

    private Expression ParseNew()
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(ParseNew);
        }

        var start = _current.Start;
        Advance(); // 'new'
        if (Check(TokenKind.Dot))
        {
            Advance();
            var prop = ParseIdentifierName();
            return new MetaProperty("new", prop.Name) { Start = start, End = prop.End };
        }

        var callee = ParsePrimary();
        callee = ParseNewCallee(callee);
        if (_options.TypeScript && Check(TokenKind.LessThan))
        {
            TryTakeCallTypeArguments();
        }

        List<Expression> args;
        int end;
        if (Check(TokenKind.OpenParen))
        {
            (args, end) = ParseArguments();
        }
        else
        {
            args = new List<Expression>();
            end = callee.End;
        }

        return new NewExpression(callee, args) { Start = start, End = end };
    }

    // Member accesses bind to `new`, but calls do not.
    private Expression ParseNewCallee(Expression expr)
    {
        while (true)
        {
            if (Check(TokenKind.Dot))
            {
                Advance();
                var property = ParseMemberName();
                expr = new MemberExpression(expr, property, computed: false, optional: false) { Start = expr.Start, End = property.End };
            }
            else if (Check(TokenKind.OpenBracket))
            {
                Advance();
                var index = ParseNested();
                var end = _current.End;
                Expect(TokenKind.CloseBracket, "']'");
                expr = new MemberExpression(expr, index, computed: true, optional: false) { Start = expr.Start, End = end };
            }
            else if (Check(TokenKind.NoSubstitutionTemplate) || Check(TokenKind.TemplateHead))
            {
                var quasi = ParseTemplateLiteral(tagged: true);
                expr = new TaggedTemplateExpression(expr, quasi) { Start = expr.Start, End = quasi.End };
            }
            else if (_options.TypeScript && Check(TokenKind.Exclamation) && !_current.PrecededByNewLine)
            {
                SkipNonNullAssertion();
            }
            else
            {
                break;
            }
        }
        return expr;
    }

    // Otherwise the slash in `a! / b` starts a regular expression, as it does after `!`.
    private void SkipNonNullAssertion()
    {
        _tokenizer.RepositionAfter(_current);
        Advance();
    }

    private Expression ParseParenthesized()
    {
        var start = _current.Start;
        Expect(TokenKind.OpenParen, "'('");
        var expression = ParseNested();
        var end = _current.End;
        Expect(TokenKind.CloseParen, "')'");
        return new ParenthesizedExpression(expression) { Start = start, End = end };
    }

    private Expression ParseArrayExpression()
    {
        var start = _current.Start;
        Expect(TokenKind.OpenBracket, "'['");
        var outerNoIn = _noIn;
        _noIn = false;
        var elements = new List<Expression?>();
        while (!Check(TokenKind.CloseBracket) && !Check(TokenKind.EndOfFile))
        {
            if (Check(TokenKind.Comma))
            {
                elements.Add(null); // elision
                Advance();
                continue;
            }
            if (Check(TokenKind.DotDotDot))
            {
                var s = _current.Start;
                Advance();
                var arg = ParseAssignment();
                elements.Add(new SpreadElement(arg) { Start = s, End = arg.End });
            }
            else
            {
                elements.Add(ParseAssignment());
            }
            if (!Match(TokenKind.Comma))
            {
                break;
            }
        }
        _noIn = outerNoIn;
        var end = _current.End;
        Expect(TokenKind.CloseBracket, "']'");
        return new ArrayExpression(elements) { Start = start, End = end };
    }

    private Expression ParseObjectExpression()
    {
        var start = _current.Start;
        Expect(TokenKind.OpenBrace, "'{'");
        var outerNoIn = _noIn;
        _noIn = false;
        var properties = new List<Node>();
        while (!Check(TokenKind.CloseBrace) && !Check(TokenKind.EndOfFile))
        {
            if (Check(TokenKind.DotDotDot))
            {
                var s = _current.Start;
                Advance();
                var arg = ParseAssignment();
                properties.Add(new SpreadElement(arg) { Start = s, End = arg.End });
            }
            else
            {
                properties.Add(ParseObjectMember());
            }
            if (!Match(TokenKind.Comma))
            {
                break;
            }
        }
        _noIn = outerNoIn;
        var end = _current.End;
        Expect(TokenKind.CloseBrace, "'}'");
        return new ObjectExpression(properties) { Start = start, End = end };
    }

    private Property ParseObjectMember()
    {
        var start = _current.Start;
        var async = false;
        var generator = false;
        var propertyKind = PropertyKind.Init;

        if ((Check(TokenKind.GetKeyword) || Check(TokenKind.SetKeyword)) && !IsPropertyValueFollows())
        {
            propertyKind = Check(TokenKind.GetKeyword) ? PropertyKind.Get : PropertyKind.Set;
            Advance();
        }
        else if (Check(TokenKind.AsyncKeyword) && !IsPropertyValueFollows() && !Peek().PrecededByNewLine)
        {
            async = true;
            Advance();
            if (Check(TokenKind.Asterisk))
            {
                generator = true;
                Advance();
            }
        }
        else if (Check(TokenKind.Asterisk))
        {
            generator = true;
            Advance();
        }

        var key = ParsePropertyKey(out var computed);

        if (Check(TokenKind.OpenParen) || Check(TokenKind.LessThan))
        {
            SkipTypeParameters();
            var (parameters, _) = ParseParameterList();
            SkipTypeAnnotation();
            var body = ParseBlock();
            var fn = new FunctionExpression(null, parameters, body, async, generator) { Start = start, End = body.End };
            var methodKind = propertyKind == PropertyKind.Init ? PropertyKind.Init : propertyKind;
            return new Property(key, fn, methodKind, computed, shorthand: false, method: true) { Start = start, End = body.End };
        }

        if (propertyKind is PropertyKind.Get or PropertyKind.Set)
        {
            // `get`/`set` used as a plain shorthand key.
            return new Property(key, key, PropertyKind.Init, computed: false, shorthand: true, method: false) { Start = start, End = key.End };
        }

        if (Match(TokenKind.Colon))
        {
            var value = ParseAssignment();
            return new Property(key, value, PropertyKind.Init, computed, shorthand: false, method: false) { Start = start, End = value.End };
        }

        // Shorthand, optionally with a default value for destructuring patterns.
        Node? shorthandValue = key;
        var end = key.End;
        if (Match(TokenKind.Equals))
        {
            var def = ParseAssignment();
            shorthandValue = def;
            end = def.End;
        }
        return new Property(key, shorthandValue, PropertyKind.Init, computed: false, shorthand: true, method: false) { Start = start, End = end };
    }

    private bool IsPropertyValueFollows()
    {
        var next = Peek().Kind;
        return next is TokenKind.Colon or TokenKind.OpenParen or TokenKind.Comma
            or TokenKind.CloseBrace or TokenKind.Equals or TokenKind.LessThan;
    }

    private Node ParsePropertyKey(out bool computed)
    {
        computed = false;
        if (Check(TokenKind.OpenBracket))
        {
            computed = true;
            Advance();
            var outerNoIn = _noIn;
            _noIn = false;
            var expr = ParseAssignment();
            _noIn = outerNoIn;
            Expect(TokenKind.CloseBracket, "']'");
            return expr;
        }
        if (Check(TokenKind.StringLiteral))
        {
            return MakeStringLiteralAndAdvance();
        }
        if (Check(TokenKind.NumericLiteral))
        {
            var t = _current;
            Advance();
            return new NumericLiteral(t.Value ?? _tokenizer.GetText(t)) { Start = t.Start, End = t.End };
        }
        if (Check(TokenKind.BigIntLiteral))
        {
            var t = _current;
            Advance();
            return new BigIntLiteral(t.Value ?? _tokenizer.GetText(t)) { Start = t.Start, End = t.End };
        }
        if (Check(TokenKind.PrivateIdentifier))
        {
            var t = _current;
            Advance();
            return new PrivateIdentifier(t.Value ?? "#") { Start = t.Start, End = t.End };
        }
        var token = _current;
        var name = CurrentText();
        Advance();
        return new Identifier(name) { Start = token.Start, End = token.End };
    }

    private Expression ParseFunctionExpression(bool async)
    {
        var start = _current.Start;
        Expect(TokenKind.FunctionKeyword, "'function'");
        var generator = Match(TokenKind.Asterisk);
        Identifier? id = Keywords.IsIdentifierName(_current.Kind) && !Check(TokenKind.OpenParen)
            ? ParseIdentifierName()
            : null;
        SkipTypeParameters();
        var (parameters, _) = ParseParameterList();
        SkipTypeAnnotation();
        var body = ParseBlock();
        return new FunctionExpression(id, parameters, body, async, generator) { Start = start, End = body.End };
    }

    private Expression ParseClassExpression()
    {
        var start = _current.Start;
        var (id, superClass, body) = ParseClassTail();
        return new ClassExpression(id, superClass, body) { Start = start, End = body.End };
    }

    private Expression ParseYield()
    {
        var start = _current.Start;
        var end = _current.End;
        Advance();
        var delegated = !_current.PrecededByNewLine && Match(TokenKind.Asterisk);
        Expression? argument = null;
        if (delegated || (!_current.PrecededByNewLine && IsExpressionStart(_current.Kind)))
        {
            argument = ParseAssignment();
        }
        return new YieldExpression(argument, delegated) { Start = start, End = argument?.End ?? end };
    }

    private static bool IsExpressionStart(TokenKind kind) => kind switch
    {
        TokenKind.NumericLiteral or TokenKind.BigIntLiteral or TokenKind.StringLiteral
            or TokenKind.RegExpLiteral or TokenKind.NoSubstitutionTemplate or TokenKind.TemplateHead
            or TokenKind.TrueKeyword or TokenKind.FalseKeyword or TokenKind.NullKeyword
            or TokenKind.ThisKeyword or TokenKind.SuperKeyword or TokenKind.PrivateIdentifier
            or TokenKind.OpenParen or TokenKind.OpenBracket or TokenKind.OpenBrace
            or TokenKind.FunctionKeyword or TokenKind.ClassKeyword or TokenKind.NewKeyword or TokenKind.ImportKeyword
            or TokenKind.Plus or TokenKind.Minus or TokenKind.PlusPlus or TokenKind.MinusMinus
            or TokenKind.Exclamation or TokenKind.Tilde or TokenKind.TypeOfKeyword
            or TokenKind.VoidKeyword or TokenKind.DeleteKeyword
            or TokenKind.Slash or TokenKind.SlashEquals or TokenKind.LessThan or TokenKind.At => true,
        TokenKind.OfKeyword => false,
        _ => Keywords.IsIdentifierName(kind),
    };

    // -- parameters --------------------------------------------------------

    private List<Parameter> ParseParameters()
    {
        var (list, _) = ParseParameterList();
        return list;
    }

    private (List<Parameter> Parameters, int End) ParseParameterList()
    {
        Expect(TokenKind.OpenParen, "'('");
        var outerNoIn = _noIn;
        _noIn = false;
        List<string>? properties = null;
        var list = new List<Parameter>();
        while (!Check(TokenKind.CloseParen) && !Check(TokenKind.EndOfFile))
        {
            // Only TypeScript has decorators for parameters.
            var decorators = ParseDecorators();
            // The type of `this` is declared like a parameter, but is not one.
            if (_options.TypeScript && Match(TokenKind.ThisKeyword))
            {
                SkipTypeAnnotation();
                Match(TokenKind.Comma);
                continue;
            }

            // Parameter property modifiers (TS): public / private / protected / readonly / override.
            var isProperty = false;
            while (_options.TypeScript && IsParameterModifier(_current.Kind))
            {
                isProperty = true;
                Advance();
            }

            var start = _current.Start;
            var rest = Match(TokenKind.DotDotDot);
            var pattern = ParseBindingTarget();
            Match(TokenKind.Question); // optional parameter (TS)
            var type = SkipTypeAnnotation();
            Expression? initializer = null;
            if (Match(TokenKind.Equals))
            {
                initializer = ParseAssignment();
            }
            list.Add(new Parameter(pattern, initializer, rest) { Start = start, End = initializer?.End ?? pattern.End, Decorators = [.. decorators], Type = type });

            if (isProperty && pattern is Identifier property)
            {
                (properties ??= []).Add(property.Name);
            }

            if (!Match(TokenKind.Comma))
            {
                break;
            }
        }
        _parameterProperties = properties;
        _noIn = outerNoIn;
        var end = _current.End;
        Expect(TokenKind.CloseParen, "')'");
        return (list, end);
    }

    private bool IsParameterModifier(TokenKind kind)
    {
        if (kind is not (TokenKind.PublicKeyword or TokenKind.PrivateKeyword
            or TokenKind.ProtectedKeyword or TokenKind.ReadonlyKeyword or TokenKind.OverrideKeyword))
        {
            return false;
        }
        // Only a modifier if another binding follows.
        var next = Peek().Kind;
        return next is not (TokenKind.Comma or TokenKind.CloseParen or TokenKind.Colon
            or TokenKind.Question or TokenKind.Equals);
    }

    // -- templates ---------------------------------------------------------

    private TemplateLiteral ParseTemplateLiteral(bool tagged = false)
    {
        var start = _current.Start;
        var quasis = new List<TemplateElement> { MakeTemplateElement(tagged) };
        var expressions = new List<Expression>();
        var isTail = Check(TokenKind.NoSubstitutionTemplate);
        Advance(); // load first token of the first substitution (or past the literal)

        while (!isTail)
        {
            expressions.Add(ParseNested());

            if (!Check(TokenKind.CloseBrace))
            {
                Error("Expected '}' in template literal.");
                // The printer expects one more chunk than there are expressions.
                quasis.Add(new TemplateElement(string.Empty, string.Empty, tail: true) { Start = _current.Start, End = _current.Start });
                break;
            }

            _current = _tokenizer.ReScanTemplateContinuationAt(_current);
            isTail = Check(TokenKind.TemplateTail);
            quasis.Add(MakeTemplateElement(tagged));
            Advance(); // load the token following this template chunk
        }

        return new TemplateLiteral(quasis, expressions) { Start = start, End = quasis[^1].End };
    }

    private TemplateElement MakeTemplateElement(bool tagged)
    {
        var token = _current;

        if (!tagged && token.HasFlag(TokenFlags.ContainsInvalidEscape))
        {
            Error("Invalid escape sequence in template literal.");
        }

        // Strip the delimiters: ` or } in front and ` or ${ at the end.
        var isTail = token.Kind is TokenKind.NoSubstitutionTemplate or TokenKind.TemplateTail;
        var end = token.IsUnterminated ? token.End : token.End - (isTail ? 1 : 2);
        var raw = _source.Substring(token.Start + 1, System.Math.Max(0, end - token.Start - 1));

        if (raw.Contains('\r'))
        {
            raw = raw.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        return new TemplateElement(token.Value ?? string.Empty, raw, isTail) { Start = token.Start, End = token.End };
    }

    // -- arrow detection ---------------------------------------------------

    private (bool IsArrow, bool Async) DetectArrow(out bool hasReturnType)
    {
        var kind = _current.Kind;
        hasReturnType = false;

        if (kind == TokenKind.AsyncKeyword)
        {
            var next = Peek();

            if (next.PrecededByNewLine)
            {
                return (false, false);
            }

            if (next.Kind == TokenKind.Arrow)
            {
                return (true, false); // a parameter named `async`
            }

            return (next.Kind == TokenKind.OpenParen || Keywords.IsIdentifierName(next.Kind)
                || (next.Kind == TokenKind.LessThan && _options.TypeScript)
                ? ScanIsArrow(afterAsync: true, out hasReturnType)
                : false, true);
        }

        if (kind == TokenKind.OpenParen)
        {
            return (ScanIsArrow(afterAsync: false, out hasReturnType), false);
        }

        if (kind == TokenKind.LessThan && _options.TypeScript && (!_options.Jsx || IsGenericArrowInJsx()))
        {
            return (ScanIsArrow(afterAsync: false, out hasReturnType), false);
        }

        if (Keywords.IsIdentifierName(kind) && Peek().Kind == TokenKind.Arrow)
        {
            return (true, false);
        }

        return (false, false);
    }

    // In .tsx files `<T>(x) …` is an element. The type parameters of an arrow function
    // have to be written as `<T,>` or `<T extends U>`.
    private bool IsGenericArrowInJsx()
    {
        var state = _tokenizer.Snapshot();
        var current = _current;
        Advance(); // <
        Match(TokenKind.ConstKeyword);
        var result = Keywords.IsIdentifierName(_current.Kind);
        Advance();

        if (Match(TokenKind.ExtendsKeyword))
        {
            result = result && _current.Kind is not (TokenKind.Equals or TokenKind.GreaterThan or TokenKind.Slash);
        }
        else
        {
            result = result && (Check(TokenKind.Comma) || Check(TokenKind.Equals));
        }

        _tokenizer.Reset(state);
        _current = current;
        return result;
    }

    /// <summary>
    /// Looks ahead to find out if an arrow function starts at the current token.
    /// <paramref name="hasReturnType"/> tells that this is due to an <c>=&gt;</c>
    /// after a type, i.e. that the code also has another reading in a conditional.
    /// </summary>
    private bool ScanIsArrow(bool afterAsync, out bool hasReturnType)
    {
        var state = _tokenizer.Snapshot();
        var current = _current;
        var result = false;
        hasReturnType = false;

        if (afterAsync)
        {
            Advance(); // consume async -> current should be '(', '<' or the parameter
        }

        if (Keywords.IsIdentifierName(_current.Kind))
        {
            Advance();
            result = Check(TokenKind.Arrow);
        }
        else if ((!Check(TokenKind.LessThan) || TrySkipTypeParameters()) && Check(TokenKind.OpenParen) && CanStartParameters())
        {
            SkipBalanced();

            // After ')', a `=>` marks the parenthesized list as arrow parameters.
            // A `:` can introduce a TypeScript return type (`(x): T => y`) — but
            // ONLY when a `=>` actually follows the type. Otherwise the `:` belongs
            // to an enclosing ternary (`cond ? (x) : y`), which must not be treated
            // as an arrow.
            result = Check(TokenKind.Arrow);

            if (!result && _options.TypeScript && Match(TokenKind.Colon))
            {
                result = hasReturnType = TrySkipType() && Check(TokenKind.Arrow);
            }
        }

        _tokenizer.Reset(state);
        _current = current;
        return result;
    }

    // Most parentheses can be ruled out by their first token already, which saves
    // scanning them to the end (they may well contain a whole program).
    private bool CanStartParameters()
    {
        var next = Peek().Kind;
        return next is TokenKind.CloseParen or TokenKind.OpenBrace or TokenKind.OpenBracket
            or TokenKind.DotDotDot or TokenKind.At
            || Keywords.IsIdentifierName(next);
    }

    private Expression ParseArrowFunction(bool async)
    {
        var start = _current.Start;
        if (async)
        {
            Advance(); // async
        }

        List<Parameter> parameters;
        SkipTypeParameters();
        if (Check(TokenKind.OpenParen))
        {
            parameters = ParseParameters();
        }
        else
        {
            var id = ParseIdentifierName();
            parameters = new List<Parameter> { new Parameter(id, null, rest: false) { Start = id.Start, End = id.End } };
        }

        SkipTypeAnnotation(); // `: T` before `=>`
        Expect(TokenKind.Arrow, "'=>'");

        Node body = Check(TokenKind.OpenBrace) ? ParseBlock() : ParseAssignment();
        return new ArrowFunctionExpression(parameters, body, async) { Start = start, End = body.End };
    }
}
