namespace NetPack.Syntax;

using System.Collections.Generic;
using NetPack.Syntax.Ast;

/// <summary>
/// TypeScript-specific parsing. NetPack erases types rather than modelling them:
/// type annotations, parameters' type info, generics, <c>as</c>/<c>satisfies</c>
/// and non-null assertions are consumed and dropped so the resulting AST is plain
/// JavaScript. Whole type-only declarations (<c>interface</c>, <c>type</c>,
/// <c>declare ...</c>, overload signatures) collapse to a
/// <see cref="TypeOnlyDeclaration"/> that the printer skips.
///
/// No type AST is built, but the recognizer follows the grammar of types closely
/// enough to know exactly where a type ends. That matters because there is often no
/// delimiter to look for: in <c>f(): { a: 1 } { }</c> the first brace belongs to the
/// type, while in <c>type A = B</c> followed by a new line it is the line break that
/// ends it. The <c>TrySkip…</c> methods report whether a type was found, so that
/// they can also be used to look ahead.
/// </summary>
public sealed partial class Parser
{
    // Set while the `extends` operand of a conditional type is read, where a nested
    // `extends` constrains an `infer` instead of starting another conditional type.
    private bool _noConditionalType;

    // -- positions that may hold a type --------------------------------------

    /// <summary>Consumes <c>: Type</c> if present (variables, parameters, fields and
    /// return types).</summary>
    private TypeRange? SkipTypeAnnotation()
    {
        if (_options.TypeScript && Match(TokenKind.Colon))
        {
            var start = _current.Start;
            SkipType();
            return new TypeRange(start, _current.Start);
        }

        return null;
    }

    /// <summary>Consumes a <c>&lt;...&gt;</c> type parameter list if present.</summary>
    private void SkipTypeParameters()
    {
        if (_options.TypeScript && Check(TokenKind.LessThan) && !TrySkipTypeParameters())
        {
            Error("Expected type parameters.");
        }
    }

    /// <summary>Consumes a <c>&lt;...&gt;</c> type argument list if present.</summary>
    private void SkipTypeArguments()
    {
        if (_options.TypeScript && Check(TokenKind.LessThan) && !TrySkipTypeArguments())
        {
            Error("Expected type arguments.");
        }
    }

    private void SkipType()
    {
        if (!TrySkipType())
        {
            Error("Expected a type.");
        }
    }

    /// <summary>Consumes an <c>as</c> / <c>satisfies</c> type operator suffix.</summary>
    private bool TrySkipAsExpression()
    {
        if (!_options.TypeScript || _current.PrecededByNewLine
            || !(Check(TokenKind.AsKeyword) || Check(TokenKind.SatisfiesKeyword)))
        {
            return false;
        }

        Advance();
        SkipType();
        return true;
    }

    /// <summary>
    /// Attempts to consume the type arguments of a call, a tagged template or an
    /// instantiation (<c>foo&lt;T&gt;(x)</c>, <c>foo&lt;T&gt;`x`</c>,
    /// <c>const f = foo&lt;T&gt;;</c>). Backtracks if the <c>&lt;</c> turns out to be
    /// a relational operator.
    /// </summary>
    private bool TryTakeCallTypeArguments()
    {
        if (!_options.TypeScript || !Check(TokenKind.LessThan))
        {
            return false;
        }

        var state = _tokenizer.Snapshot();
        var current = _current;

        if (TrySkipTypeArguments() && CanFollowTypeArguments())
        {
            return true;
        }

        _tokenizer.Reset(state);
        _current = current;
        return false;
    }

    // The rule TypeScript itself uses to tell `f<T>(x)` from `a < b > (c)`.
    private bool CanFollowTypeArguments() => _current.Kind switch
    {
        TokenKind.OpenParen or TokenKind.NoSubstitutionTemplate or TokenKind.TemplateHead => true,
        TokenKind.LessThan or TokenKind.GreaterThan or TokenKind.Plus or TokenKind.Minus => false,
        _ => _current.PrecededByNewLine
            || GetBinaryPrecedence(_current.Kind) > 0
            || !IsExpressionStart(_current.Kind),
    };

    // -- the grammar of types --------------------------------------------------

    private bool TrySkipType()
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(TrySkipType);
        }

        if (IsFunctionTypeStart())
        {
            return TrySkipFunctionType();
        }

        if (!TrySkipUnionType())
        {
            return false;
        }

        if (_noConditionalType || !Check(TokenKind.ExtendsKeyword) || _current.PrecededByNewLine)
        {
            return true;
        }

        // `T extends U ? X : Y`
        Advance();
        _noConditionalType = true;
        var hasConstraint = TrySkipType();
        _noConditionalType = false;

        return hasConstraint
            && Match(TokenKind.Question) && TrySkipType()
            && Match(TokenKind.Colon) && TrySkipType();
    }

    private bool TrySkipUnionType()
    {
        do
        {
            // An operator may also lead the first (or a nested) operand.
            while (Match(TokenKind.Bar) || Match(TokenKind.Ampersand))
            {
            }

            if (!(IsFunctionTypeStart() ? TrySkipFunctionType() : TrySkipTypeOperand()))
            {
                return false;
            }
        }
        while (Check(TokenKind.Bar) || Check(TokenKind.Ampersand));

        return true;
    }

    private bool TrySkipTypeOperand()
    {
        while (_current.Kind is TokenKind.KeyOfKeyword or TokenKind.UniqueKeyword or TokenKind.ReadonlyKeyword
            && IsTypeOperandStart(Peek().Kind))
        {
            Advance();
        }

        if (Check(TokenKind.InferKeyword) && Keywords.IsIdentifierName(Peek().Kind))
        {
            Advance(); // infer
            Advance(); // name
            SkipInferConstraint();
            return true;
        }

        if (Check(TokenKind.AssertsKeyword) && Peek() is { PrecededByNewLine: false } subject
            && (Keywords.IsIdentifierName(subject.Kind) || subject.Kind == TokenKind.ThisKeyword))
        {
            Advance(); // asserts
        }

        if (!TrySkipPrimaryType())
        {
            return false;
        }

        // `x is T` / `this is T`
        if (Check(TokenKind.IsKeyword) && !_current.PrecededByNewLine)
        {
            Advance();
            return TrySkipType();
        }

        // Array and indexed access types: `T[]`, `T["a"][number]`.
        while (Check(TokenKind.OpenBracket) && !_current.PrecededByNewLine)
        {
            SkipBalanced();
        }

        return true;
    }

    private bool TrySkipPrimaryType()
    {
        switch (_current.Kind)
        {
            case TokenKind.OpenParen:
            case TokenKind.OpenBracket:
            case TokenKind.OpenBrace:
                if (!SkipBalanced())
                {
                    Error("Unterminated type.");
                }

                return true;

            case TokenKind.TemplateHead:
                SkipToken();
                return true;

            case TokenKind.Minus:
                Advance();
                return Match(TokenKind.NumericLiteral) || Match(TokenKind.BigIntLiteral);

            case TokenKind.StringLiteral:
            case TokenKind.NumericLiteral:
            case TokenKind.BigIntLiteral:
            case TokenKind.NoSubstitutionTemplate:
            case TokenKind.TrueKeyword:
            case TokenKind.FalseKeyword:
            case TokenKind.NullKeyword:
            case TokenKind.VoidKeyword:
            case TokenKind.ThisKeyword:
            case TokenKind.ConstKeyword: // `as const`
                Advance();
                return true;

            case TokenKind.TypeOfKeyword:
                Advance();
                return Check(TokenKind.ImportKeyword) || Check(TokenKind.ThisKeyword) || Keywords.IsIdentifierName(_current.Kind)
                    ? TrySkipTypeReference()
                    : false;

            case TokenKind.ImportKeyword:
                return TrySkipTypeReference();

            // The names of the built-in types never take arguments, i.e. a `<` after
            // them is an operator: `x as number < 2`.
            case TokenKind.AnyKeyword or TokenKind.UnknownKeyword or TokenKind.NeverKeyword
                or TokenKind.StringKeyword or TokenKind.NumberKeyword or TokenKind.BooleanKeyword
                or TokenKind.BigIntKeyword or TokenKind.SymbolKeyword or TokenKind.ObjectKeyword
                or TokenKind.UndefinedKeyword when Peek().Kind != TokenKind.Dot:
                Advance();
                return true;

            default:
                return Keywords.IsIdentifierName(_current.Kind) && TrySkipTypeReference();
        }
    }

    /// <summary>Consumes <c>Name.Name&lt;Args&gt;</c> or <c>import("x").Name&lt;Args&gt;</c>.</summary>
    private bool TrySkipTypeReference()
    {
        var isImport = Check(TokenKind.ImportKeyword);
        Advance();

        if (isImport)
        {
            if (!Check(TokenKind.OpenParen))
            {
                return false;
            }

            SkipBalanced();
        }

        while (Match(TokenKind.Dot))
        {
            Advance(); // any name, including reserved words
        }

        return !Check(TokenKind.LessThan) || _current.PrecededByNewLine || TrySkipTypeArguments();
    }

    // `infer U extends X` has a constraint, but in `infer U extends X ? A : B` (outside
    // of the operand of `extends`) it is the condition of a conditional type.
    private void SkipInferConstraint()
    {
        if (!Check(TokenKind.ExtendsKeyword))
        {
            return;
        }

        var state = _tokenizer.Snapshot();
        var current = _current;
        var outer = _noConditionalType;

        Advance();
        _noConditionalType = true;
        var hasConstraint = TrySkipType();
        _noConditionalType = outer;

        if (!hasConstraint || (!outer && Check(TokenKind.Question)))
        {
            _tokenizer.Reset(state);
            _current = current;
        }
    }

    private bool IsFunctionTypeStart()
    {
        switch (_current.Kind)
        {
            case TokenKind.LessThan:
            case TokenKind.NewKeyword:
                return true;
            case TokenKind.AbstractKeyword:
                return Peek().Kind == TokenKind.NewKeyword;
            case TokenKind.OpenParen:
                break;
            default:
                return false;
        }

        // `(a: A) => B` vs. a type in parentheses: look at the first parameter.
        var state = _tokenizer.Snapshot();
        var current = _current;
        Advance();
        var result = _current.Kind is TokenKind.CloseParen or TokenKind.DotDotDot;

        if (!result)
        {
            var isParameter = true;

            if (Check(TokenKind.OpenBrace) || Check(TokenKind.OpenBracket))
            {
                SkipBalanced();
            }
            else if (Keywords.IsIdentifierName(_current.Kind) || Check(TokenKind.ThisKeyword))
            {
                Advance();
            }
            else
            {
                isParameter = false;
            }

            result = isParameter && (_current.Kind is TokenKind.Colon or TokenKind.Comma or TokenKind.Question or TokenKind.Equals
                || (Match(TokenKind.CloseParen) && Check(TokenKind.Arrow)));
        }

        _tokenizer.Reset(state);
        _current = current;
        return result;
    }

    private bool TrySkipFunctionType()
    {
        Match(TokenKind.AbstractKeyword);
        Match(TokenKind.NewKeyword);

        if (Check(TokenKind.LessThan) && !TrySkipTypeParameters())
        {
            return false;
        }

        if (!Check(TokenKind.OpenParen))
        {
            return false;
        }

        SkipBalanced();

        // The result may be a conditional type again, wherever the function type is:
        // `A extends <V>() => V extends T ? 1 : 2 ? X : Y`
        var outer = _noConditionalType;
        _noConditionalType = false;
        var hasResult = Match(TokenKind.Arrow) && TrySkipType();
        _noConditionalType = outer;
        return hasResult;
    }

    private bool TrySkipTypeArguments()
    {
        var outer = _noConditionalType;
        _noConditionalType = false;
        Advance(); // <
        bool found;

        do
        {
            found = TrySkipType();
        }
        while (found && Match(TokenKind.Comma));

        _noConditionalType = outer;
        return found && TrySkipClosingAngle();
    }

    private bool TrySkipTypeParameters()
    {
        var outer = _noConditionalType;
        _noConditionalType = false;
        Advance(); // <
        var found = true;

        while (found && !Check(TokenKind.GreaterThan))
        {
            // Modifiers; `in` and `const` are reserved, `out` may also be the name.
            while (Check(TokenKind.ConstKeyword) || Check(TokenKind.InKeyword)
                || (Check(TokenKind.OutKeyword) && Keywords.IsIdentifierName(Peek().Kind)))
            {
                Advance();
            }

            found = Keywords.IsIdentifierName(_current.Kind);

            if (found)
            {
                Advance();
                found = (!Match(TokenKind.ExtendsKeyword) || TrySkipType())
                    && (!Match(TokenKind.Equals) || TrySkipType());
            }

            if (!Match(TokenKind.Comma))
            {
                break;
            }
        }

        _noConditionalType = outer;
        return found && TrySkipClosingAngle();
    }

    private bool TrySkipClosingAngle()
    {
        switch (_current.Kind)
        {
            case TokenKind.GreaterThan:
                Advance();
                return true;
            case TokenKind.GreaterThanEquals:
            case TokenKind.GreaterThanGreaterThan:
            case TokenKind.GreaterThanGreaterThanEquals:
            case TokenKind.GreaterThanGreaterThanGreaterThan:
            case TokenKind.GreaterThanGreaterThanGreaterThanEquals:
                _current = _tokenizer.SplitFirstCharacter(_current);
                return true;
            default:
                return false;
        }
    }

    // After `keyof`, `unique` and `readonly`: anything that is not a delimiter, in
    // which case the word is itself the name of a type.
    private static bool IsTypeOperandStart(TokenKind kind) => kind switch
    {
        TokenKind.Comma or TokenKind.Semicolon or TokenKind.Colon or TokenKind.Question or TokenKind.Dot
            or TokenKind.CloseParen or TokenKind.CloseBracket or TokenKind.CloseBrace
            or TokenKind.Equals or TokenKind.Arrow or TokenKind.Bar or TokenKind.Ampersand
            or TokenKind.LessThan or TokenKind.GreaterThan or TokenKind.EndOfFile => false,
        _ => true,
    };

    // -- TypeScript statements -------------------------------------------------

    private Statement ParseTypeScriptOrExpressionStatement()
    {
        if (!_options.TypeScript)
        {
            return ParseExpressionStatement();
        }

        // All of these words are ordinary names unless a declaration follows on the
        // same line.
        var start = _current.Start;
        var next = Peek();

        if (next.PrecededByNewLine)
        {
            return ParseExpressionStatement();
        }

        var isNamed = Keywords.IsIdentifierName(next.Kind);

        switch (_current.Kind)
        {
            case TokenKind.AbstractKeyword when next.Kind == TokenKind.ClassKeyword:
                Advance();
                return ParseClassDeclaration();

            case TokenKind.DeclareKeyword when IsDeclarationStart(next.Kind):
                Advance();
                return ParseAmbientDeclaration(start);

            case TokenKind.InterfaceKeyword when isNamed:
                return ParseInterface();

            case TokenKind.TypeKeyword when isNamed:
                return ParseTypeAlias();

            case TokenKind.EnumKeyword when isNamed:
                return ParseEnum(isConst: false);

            case TokenKind.NamespaceKeyword when isNamed:
            case TokenKind.ModuleKeyword when isNamed:
                return ParseNamespace();

            default:
                return ParseExpressionStatement();
        }
    }

    private static bool IsDeclarationStart(TokenKind kind) => kind switch
    {
        TokenKind.VarKeyword or TokenKind.LetKeyword or TokenKind.ConstKeyword
            or TokenKind.FunctionKeyword or TokenKind.AsyncKeyword
            or TokenKind.ClassKeyword or TokenKind.AbstractKeyword
            or TokenKind.InterfaceKeyword or TokenKind.TypeKeyword or TokenKind.EnumKeyword
            or TokenKind.NamespaceKeyword or TokenKind.ModuleKeyword or TokenKind.GlobalKeyword => true,
        _ => false,
    };

    private static TypeOnlyDeclaration MakeTypeOnly(int start, int end, string? name = null, NodeKind kind = NodeKind.TypeAliasDeclaration)
        => new(kind, name) { Start = start, End = end };

    /// <summary>Consumes what follows <c>declare</c>. It is parsed like the declaration
    /// it describes, which gets the end right without a semicolon, and then dropped.</summary>
    private TypeOnlyDeclaration ParseAmbientDeclaration(int start)
    {
        if (Check(TokenKind.GlobalKeyword) || Check(TokenKind.ModuleKeyword) || Check(TokenKind.NamespaceKeyword))
        {
            Advance();

            while (!Check(TokenKind.OpenBrace) && !Check(TokenKind.Semicolon) && !Check(TokenKind.EndOfFile))
            {
                if (_current.PrecededByNewLine)
                {
                    break; // `declare module "x"` without a body
                }

                Advance();
            }

            if (Check(TokenKind.OpenBrace))
            {
                SkipBalanced();
            }
            else
            {
                ConsumeSemicolon();
            }
        }
        else
        {
            ParseStatement();
        }

        return MakeTypeOnly(start, _current.Start);
    }

    private TypeOnlyDeclaration ParseInterface()
    {
        var start = _current.Start;
        Advance(); // interface
        var name = ParseIdentifierName();
        SkipTypeParameters();

        if (Match(TokenKind.ExtendsKeyword))
        {
            do
            {
                SkipType();
            }
            while (Match(TokenKind.Comma));
        }

        if (!Check(TokenKind.OpenBrace))
        {
            Error("Expected '{'.");
        }
        else if (!SkipBalanced())
        {
            Error("Unterminated interface.");
        }

        return MakeTypeOnly(start, _current.Start, name.Name, NodeKind.InterfaceDeclaration);
    }

    private TypeOnlyDeclaration ParseTypeAlias()
    {
        var start = _current.Start;
        Advance(); // type
        var name = ParseIdentifierName();
        SkipTypeParameters();
        Expect(TokenKind.Equals, "'='");
        SkipType();
        ConsumeSemicolon();
        return MakeTypeOnly(start, _current.Start, name.Name);
    }

    /// <summary>
    /// Parses <c>namespace A.B { … }</c>. One that only holds types is erased. The
    /// others exist at runtime as an object with their exports and are lowered like
    /// an enum (see <see cref="BuildMergeable"/>):
    /// <code>
    /// const A = (() =&gt; {
    ///     const A = {};
    ///     const x = 1;      // export const x = 1;
    ///     A.x = x;
    ///     return A;
    /// })();
    /// </code>
    /// </summary>
    private Statement ParseNamespace()
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(ParseNamespace);
        }

        var start = _current.Start;
        Advance(); // namespace or module (or the dot of a nested name)
        var name = ParseIdentifierName();
        IList<Statement> body;

        if (Check(TokenKind.Dot))
        {
            var nested = ParseNamespace();
            body = [nested is TypeOnlyDeclaration ? nested : new ExportNamedDeclaration(nested, new List<ExportSpecifier>(), null, false)];
        }
        else
        {
            body = ParseBlock().Body;
        }

        var end = _current.Start;
        var members = new List<Statement>();

        foreach (var statement in body)
        {
            switch (statement)
            {
                case TypeOnlyDeclaration or EmptyStatement:
                    break;
                case ExportNamedDeclaration { Declaration: { } declaration }:
                    members.Add(declaration);
                    AddNamespaceExports(members, name.Name, declaration);
                    break;
                default:
                    members.Add(statement);
                    break;
            }
        }

        return members.Count == 0
            ? MakeTypeOnly(start, end, name.Name)
            : BuildMergeable(name.Name, members, start, end);
    }

    private static void AddNamespaceExports(List<Statement> members, string container, Statement declaration)
    {
        var names = new List<string>();

        switch (declaration)
        {
            case FunctionDeclaration { Id: { } id }:
                names.Add(id.Name);
                break;
            case ClassDeclaration { Id: { } id }:
                names.Add(id.Name);
                break;
            case VariableStatement variable:
                foreach (var declarator in variable.Declarations)
                {
                    BindingNames.Collect(declarator.Id, names);
                }
                break;
        }

        foreach (var name in names)
        {
            // A constant can be copied. Everything else may still change, so that the
            // object has to refer to the variable itself.
            members.Add(declaration is VariableStatement { DeclarationKind: not VariableKind.Const }
                ? MakeLiveExport(container, name)
                : new ExpressionStatement(new AssignmentExpression(TokenKind.Equals,
                    new MemberExpression(new Identifier(container), new Identifier(name), computed: false, optional: false),
                    new Identifier(name))));
        }
    }

    // Object.defineProperty(N, "x", { enumerable: true, get: () => x, set: v => { x = v } });
    private static ExpressionStatement MakeLiveExport(string container, string name)
    {
        const string value = "__value";
        static Property Member(string key, Expression expression)
            => new(new Identifier(key), expression, PropertyKind.Init, computed: false, shorthand: false, method: false);

        var setter = new ExpressionStatement(new AssignmentExpression(TokenKind.Equals, new Identifier(name), new Identifier(value)));
        var descriptor = new ObjectExpression(new List<Node>
        {
            Member("enumerable", new BooleanLiteral(true)),
            Member("get", new ArrowFunctionExpression(new List<Parameter>(), new Identifier(name), async: false)),
            Member("set", new ArrowFunctionExpression(
                new List<Parameter> { new(new Identifier(value), null, rest: false) },
                new BlockStatement(new List<Statement> { setter }), async: false)),
        });
        var define = new MemberExpression(new Identifier("Object"), new Identifier("defineProperty"), computed: false, optional: false);

        return new ExpressionStatement(new CallExpression(define,
            new List<Expression> { new Identifier(container), new StringLiteral(name, name), descriptor }, optional: false));
    }

    /// <summary>
    /// Wraps the statements that fill the object of an enum or a namespace. Both may be
    /// declared several times and a namespace may also extend a class or function; in
    /// these cases the existing object is extended instead of declaring the name again.
    /// </summary>
    private Statement BuildMergeable(string name, List<Statement> body, int start, int end)
    {
        if (IsDeclared(name))
        {
            var extend = new ArrowFunctionExpression(
                new List<Parameter> { new(new Identifier(name), null, rest: false) },
                new BlockStatement(body), async: false);
            return new ExpressionStatement(new CallExpression(extend, new List<Expression> { new Identifier(name) }, optional: false)) { Start = start, End = end };
        }

        body.Insert(0, new VariableStatement(VariableKind.Const, new List<VariableDeclarator>
        {
            new(new Identifier(name), new ObjectExpression(new List<Node>())),
        }));
        body.Add(new ReturnStatement(new Identifier(name)));

        var create = new ArrowFunctionExpression(new List<Parameter>(), new BlockStatement(body), async: false);
        return new VariableStatement(VariableKind.Const, new List<VariableDeclarator>
        {
            new(new Identifier(name), new CallExpression(create, new List<Expression>(), optional: false)),
        })
        { Start = start, End = end };
    }

    // Looks for an earlier class, function, enum or namespace in the same block.
    private bool IsDeclared(string name)
    {
        foreach (var statement in _statements)
        {
            var declaration = statement switch
            {
                ExportNamedDeclaration named => named.Declaration,
                ExportDefaultDeclaration { Declaration: Statement value } => value,
                _ => statement,
            };

            var found = declaration switch
            {
                FunctionDeclaration function => function.Id?.Name == name,
                ClassDeclaration cls => cls.Id?.Name == name,
                VariableStatement { Declarations: [{ Id: Identifier id }] } => id.Name == name,
                _ => false,
            };

            if (found)
            {
                return true;
            }
        }

        return false;
    }

    // -- classes ---------------------------------------------------------------

    /// <summary>
    /// Adds the assignments that <c>constructor(private x) { }</c> implies. They run
    /// as soon as <c>this</c> is available, i.e. after the call of the base constructor
    /// (if any) and after a directive.
    /// </summary>
    private static int AssignParameterProperties(BlockStatement body, List<string> names)
    {
        var statements = body.Body;
        var index = 0;

        while (index < statements.Count && statements[index] is ExpressionStatement { Expression: StringLiteral })
        {
            index++;
        }

        for (var i = index; i < statements.Count; i++)
        {
            if (statements[i] is ExpressionStatement { Expression: CallExpression { Callee: SuperExpression } })
            {
                index = i + 1;
                break;
            }
        }

        foreach (var name in names)
        {
            statements.Insert(index++, new ExpressionStatement(new AssignmentExpression(TokenKind.Equals,
                new MemberExpression(new ThisExpression(), new Identifier(name), computed: false, optional: false),
                new Identifier(name))));
        }

        return index;
    }

    // `[key: string]: any` — unlike a computed name, which holds an expression.
    private bool IsIndexSignature()
    {
        if (!_options.TypeScript || !Check(TokenKind.OpenBracket))
        {
            return false;
        }

        var state = _tokenizer.Snapshot();
        var current = _current;
        Advance();
        var result = Keywords.IsIdentifierName(_current.Kind);
        Advance();
        result = result && Check(TokenKind.Colon);
        _tokenizer.Reset(state);
        _current = current;
        return result;
    }

    // -- modules ---------------------------------------------------------------

    /// <summary>
    /// Tells whether the current <c>type</c> marks a single import or export specifier
    /// as type-only, rather than being its name.
    /// </summary>
    private bool IsTypeOnlySpecifier()
    {
        if (!_options.TypeScript || !Check(TokenKind.TypeKeyword))
        {
            return false;
        }

        var state = _tokenizer.Snapshot();
        var current = _current;
        Advance();
        var result = !IsEnd();

        if (result && Match(TokenKind.AsKeyword))
        {
            // { type as }          a type named `as`
            // { type as x }        the value `type`, renamed
            // { type as as }       likewise
            // { type as as x }     a type named `as`, renamed
            if (!IsEnd())
            {
                result = Match(TokenKind.AsKeyword) && !IsEnd();
            }
        }

        _tokenizer.Reset(state);
        _current = current;
        return result;

        bool IsEnd() => Check(TokenKind.Comma) || Check(TokenKind.CloseBrace);
    }

    /// <summary>Parses the rest of <c>import x = require("y")</c> or
    /// <c>import x = Some.Name</c>, both of which are plain variables.</summary>
    private VariableStatement ParseImportAlias(Identifier name, int start)
    {
        Expect(TokenKind.Equals, "'='");
        var value = ParseLeftHandSide();
        ConsumeSemicolon();
        return new VariableStatement(VariableKind.Const, new List<VariableDeclarator>
        {
            new(name, value) { Start = name.Start, End = value.End },
        })
        { Start = start, End = value.End };
    }
}
