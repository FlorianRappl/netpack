namespace NetPack.Graph;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using AstNode = NetPack.Syntax.Ast.Node;

/// <summary>
/// The names that are replaced by a constant expression at build time: those given with
/// <c>--define</c>, <c>process.env.NODE_ENV</c>, and the variables of <c>.env</c> files
/// (<c>import.meta.env.X</c>).
///
/// It is the syntax tree in which they are replaced. So a text that happens to contain the
/// name stays as it is, just like a variable that somebody else declared, or an assignment.
/// </summary>
internal sealed class Constants
{
    private readonly List<Constant> _constants = [];
    private readonly List<KeyValuePair<string, string>> _texts = [];

    /// <summary>
    /// Creates the constants from the given names and expressions. Where one of them is not
    /// valid JavaScript on its own, it is replaced in the text of the file instead.
    /// </summary>
    public Constants(IEnumerable<KeyValuePair<string, string>> defines)
    {
        foreach (var define in defines)
        {
            if (GetPath(define.Key) is { } path && Parse(define.Value) is { } value)
            {
                _constants.Add(new Constant(path, value, define.Value));
            }
            else
            {
                _texts.Add(define);
            }
        }
    }

    private sealed record Constant(string[] Path, SourceFile Value, string Text)
    {
        public string Root => Path[0];

        public string Name => Path[^1];
    }

    /// <summary>Replaces those that are no names in the sense of JavaScript.</summary>
    public string ReplaceText(string content)
    {
        foreach (var (key, value) in _texts)
        {
            content = content.Replace(key, value, StringComparison.Ordinal);
        }

        return content;
    }

    /// <summary>
    /// Provides what the result depends on besides the content of the file, i.e. the values
    /// of all constants that it might refer to.
    /// </summary>
    public string GetKey(string content)
    {
        var sb = default(StringBuilder);

        foreach (var constant in Find(content))
        {
            (sb ??= new()).Append('\0').AppendJoin('.', constant.Path).Append('=').Append(constant.Text);
        }

        return sb?.ToString() ?? "";
    }

    public void Replace(SourceFile ast, string content)
    {
        var constants = Find(content).ToList();

        if (constants.Count > 0)
        {
            new Rewriter(constants).Rewrite(ast);
        }
    }

    private IEnumerable<Constant> Find(string content)
        // The name alone, e.g. `DEV` or `MODE`, is a part of many others.
        => _constants.Where(m => content.Contains(m.Name, StringComparison.Ordinal) && content.Contains(m.Root, StringComparison.Ordinal));

    private static string[]? GetPath(string key)
    {
        const string meta = "import.meta.";
        string[] path = key.StartsWith(meta, StringComparison.Ordinal) ? ["import.meta", .. key[meta.Length..].Split('.')] : key.Split('.');
        return path.All(m => m == "import.meta" || CharUtil.IsIdentifierName(m)) ? path : null;
    }

    private static SourceFile? Parse(string value)
    {
        var ast = Parser.ParseModule($"({value}\n)", "define.js", new ParserOptions { Tolerant = true });
        return ast is { Diagnostics.Count: 0, Body: [ExpressionStatement { Expression: ParenthesizedExpression }] } ? ast : null;
    }

    /// <summary>
    /// Provides what remains of a statement whose condition is known. Variables that are
    /// declared by the other branch exist nevertheless, as <c>var</c> belongs to the whole
    /// function.
    /// </summary>
    public static Statement Select(IfStatement node, bool isTrue)
    {
        var (kept, dropped) = isTrue ? (node.Consequent, node.Alternate) : (node.Alternate, node.Consequent);
        var names = new HashSet<string>();

        if (dropped is not null)
        {
            VarCollector.Collect([dropped], names);
        }

        if (names.Count == 0)
        {
            return kept ?? new EmptyStatement { Start = node.Start, End = node.End };
        }

        var variables = new VariableStatement(VariableKind.Var, [.. names.Select(m => new VariableDeclarator(new Identifier(m), null))]) { Start = node.Start, End = node.End };
        return kept is null ? variables : new BlockStatement([variables, kept]) { Start = node.Start, End = node.End };
    }

    private sealed class Rewriter(List<Constant> constants) : VariableRewriter
    {
        // The constants in the tree and what has been derived from them.
        private readonly HashSet<AstNode> _known = [];

        public void Rewrite(SourceFile ast)
        {
            var names = LexicalNames(ast.Body) ?? [];
            names.AddRange(ast.Body.OfType<ImportDeclaration>().SelectMany(m => m.Specifiers).Select(m => m.Local.Name));
            VarCollector.Collect(ast.Body, names);

            foreach (var name in GetGlobals(ast.Body))
            {
                names.RemoveAll(m => m == name);
            }

            Enter(names);
            Visit(ast);
        }

        // Whoever gets `process` from the module with that name has the same object.
        private static IEnumerable<string> GetGlobals(IList<Statement> body)
        {
            foreach (var statement in body)
            {
                if (statement is ImportDeclaration { Source.Value: "process" or "node:process", Specifiers: [{ Local.Name: "process" }] })
                {
                    yield return "process";
                }
                else if (statement is VariableStatement variable && variable.Declarations.Any(IsProcess))
                {
                    yield return "process";
                }
            }

            static bool IsProcess(VariableDeclarator declarator) => declarator is
            {
                Id: Identifier { Name: "process" },
                Init: CallExpression { Callee: Identifier { Name: "require" }, Arguments: [StringLiteral { Value: "process" or "node:process" }] },
            };
        }

        // These two are asked for each variable, so they should not allocate anything.
        protected override bool IsOfInterest(string name)
        {
            foreach (var constant in constants)
            {
                if (constant.Root == name)
                {
                    return true;
                }
            }

            return false;
        }

        protected override Expression? Replace(Identifier variable)
        {
            foreach (var constant in constants)
            {
                if (constant.Path.Length == 1 && constant.Root == variable.Name)
                {
                    return Create(constant, variable);
                }
            }

            return null;
        }

        protected override AstNode VisitMemberExpression(MemberExpression node)
            => Find(node) is { } constant ? Create(constant, node) : base.VisitMemberExpression(node);

        private Constant? Find(AstNode node)
        {
            foreach (var constant in constants)
            {
                if (Matches(node, constant.Path) && !IsDeclared(constant.Root))
                {
                    return constant;
                }
            }

            return null;
        }

        private static bool Matches(AstNode node, string[] path)
        {
            for (var i = path.Length - 1; i > 0; i--)
            {
                if (node is not MemberExpression member || GetName(member) != path[i])
                {
                    return false;
                }

                node = member.Object;
            }

            return node switch
            {
                Identifier id => id.Name == path[0],
                MetaProperty { Meta: "import", Property: "meta" } => path[0] == "import.meta",
                _ => false,
            };
        }

        private static string? GetName(MemberExpression node) => node.Property switch
        {
            Identifier id when !node.Computed => id.Name,
            StringLiteral text when node.Computed => text.Value,
            _ => null,
        };

        private Expression Create(Constant constant, AstNode origin)
        {
            var copy = AstCloner.Clone(constant.Value, (_, node) => (node.Start, node.End) = (origin.Start, origin.End));
            // The printer adds the parentheses where they are needed.
            return Know(((ParenthesizedExpression)((ExpressionStatement)copy.Body[0]).Expression).Expression);
        }

        // -- what is decided by them ---------------------------------------------------

        private Expression Know(Expression value)
        {
            _known.Add(value);
            return value;
        }

        private Expression Know(bool value, AstNode origin)
            => Know(new BooleanLiteral(value) { Start = origin.Start, End = origin.End });

        private bool IsKnown(AstNode node)
            => Unwrap(node) is Identifier or StringLiteral or NumericLiteral or BooleanLiteral or NullLiteral && _known.Contains(Unwrap(node));

        private static AstNode Unwrap(AstNode node)
        {
            while (node is ParenthesizedExpression group)
            {
                node = group.Expression;
            }

            return node;
        }

        /// <summary>Tells which way a condition goes, if a constant decides that.</summary>
        private bool? Decide(Expression node) => !IsKnown(node) ? null : Unwrap(node) switch
        {
            BooleanLiteral value => value.Value,
            StringLiteral text => text.Value.Length > 0,
            NumericLiteral number => number.Raw.AsSpan().ContainsAnyInRange('1', '9') ? true : number.Raw == "0" ? false : null,
            NullLiteral or Identifier { Name: "undefined" } => false,
            _ => null,
        };

        private static bool? AreEqual(AstNode left, AstNode right) => (left, right) switch
        {
            (StringLiteral a, StringLiteral b) => a.Value == b.Value,
            (BooleanLiteral a, BooleanLiteral b) => a.Value == b.Value,
            (NumericLiteral a, NumericLiteral b) when a.Raw == b.Raw => true,
            (NullLiteral, NullLiteral) => true,
            (Identifier { Name: "undefined" }, Identifier { Name: "undefined" }) => true,
            _ => null,
        };

        protected override AstNode VisitIfStatement(IfStatement node)
        {
            base.VisitIfStatement(node);
            return Decide(node.Test) is { } isTrue ? Select(node, isTrue) : node;
        }

        protected override AstNode VisitConditionalExpression(ConditionalExpression node)
        {
            base.VisitConditionalExpression(node);
            return Decide(node.Test) is { } isTrue ? (isTrue ? node.Consequent : node.Alternate) : node;
        }

        protected override AstNode VisitLogicalExpression(LogicalExpression node)
        {
            base.VisitLogicalExpression(node);
            var spine = new Stack<LogicalExpression>();
            Expression current = node;

            while (current is LogicalExpression logical)
            {
                spine.Push(logical);
                current = logical.Left;
            }

            while (spine.TryPop(out var logical))
            {
                logical.Left = current;
                bool? isDone = logical.Operator switch
                {
                    TokenKind.AmpersandAmpersand => !Decide(current),
                    TokenKind.BarBar => Decide(current),
                    _ when !IsKnown(current) => null,
                    _ => Unwrap(current) is not (NullLiteral or Identifier { Name: "undefined" }),
                };
                current = isDone is null ? logical : isDone.Value ? current : logical.Right;
            }

            return current;
        }

        protected override AstNode VisitBinaryExpression(BinaryExpression node)
        {
            base.VisitBinaryExpression(node);
            bool? isNegated = node.Operator switch
            {
                TokenKind.EqualsEquals or TokenKind.EqualsEqualsEquals => false,
                TokenKind.ExclamationEquals or TokenKind.ExclamationEqualsEquals => true,
                _ => null,
            };

            return isNegated is not null && (IsKnown(node.Left) || IsKnown(node.Right)) && AreEqual(Unwrap(node.Left), Unwrap(node.Right)) is { } isEqual
                ? Know(isEqual != isNegated, node)
                : node;
        }

        protected override AstNode VisitExpressionStatement(ExpressionStatement node)
        {
            base.VisitExpressionStatement(node);
            return IsKnown(node.Expression) && Decide(node.Expression) is not null ? new EmptyStatement { Start = node.Start, End = node.End } : node;
        }

        protected override AstNode VisitCallExpression(CallExpression node)
        {
            var isMethod = Unwrap(node.Callee) is MemberExpression or Identifier;
            base.VisitCallExpression(node);

            // `(DEBUG || a.log)()` calls the function without `a` as its `this`.
            if (!isMethod && Unwrap(node.Callee) is MemberExpression method)
            {
                node.Callee = new ParenthesizedExpression(new SequenceExpression([new NumericLiteral("0"), method]));
            }

            return node;
        }

        // -- what is written to stays ------------------------------------------------

        // Within a pattern this is not worth to be told apart from its defaults.
        private bool IsTarget(AstNode node) => node is ArrayExpression or ObjectExpression || Find(node) is not null;

        protected override AstNode VisitAssignmentExpression(AssignmentExpression node)
        {
            if (!IsTarget(node.Left))
            {
                return base.VisitAssignmentExpression(node);
            }

            node.Right = Ex(node.Right);
            return node;
        }

        protected override AstNode VisitUpdateExpression(UpdateExpression node)
            => IsTarget(node.Argument) ? node : base.VisitUpdateExpression(node);

        protected override AstNode VisitUnaryExpression(UnaryExpression node)
        {
            if (node.Operator == TokenKind.DeleteKeyword && IsTarget(node.Argument))
            {
                return node;
            }

            base.VisitUnaryExpression(node);
            return node.Operator switch
            {
                TokenKind.Exclamation when Decide(node.Argument) is { } isTrue => Know(!isTrue, node),
                TokenKind.TypeOfKeyword when IsKnown(node.Argument) && GetTypeName(Unwrap(node.Argument)) is { } type => Know(new StringLiteral(type, type) { Start = node.Start, End = node.End }),
                _ => node,
            };

            static string? GetTypeName(AstNode value) => value switch
            {
                StringLiteral => "string",
                BooleanLiteral => "boolean",
                NumericLiteral => "number",
                _ => null,
            };
        }

        protected override AstNode VisitForInStatement(ForInStatement node)
        {
            if (!IsTarget(node.Left))
            {
                return base.VisitForInStatement(node);
            }

            node.Right = Ex(node.Right);
            node.Body = St(node.Body);
            return node;
        }

        protected override AstNode VisitForOfStatement(ForOfStatement node)
        {
            if (!IsTarget(node.Left))
            {
                return base.VisitForOfStatement(node);
            }

            node.Right = Ex(node.Right);
            node.Body = St(node.Body);
            return node;
        }
    }
}
