namespace NetPack.Syntax.Printer;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NetPack.Syntax;
using NetPack.Syntax.Ast;

/// <summary>Options controlling <see cref="JsPrinter"/> output.</summary>
public readonly record struct PrinterOptions
{
    /// <summary>Emit compact output: no indentation, minimal whitespace. This is
    /// the whitespace-level minification NetPack applies for optimized builds.</summary>
    public bool Minify { get; init; }

    /// <summary>Escape U+2028 and U+2029 in strings, which used to be line breaks even there
    /// (before ES2019).</summary>
    internal bool EscapeSeparators { get; init; }

    public static PrinterOptions Pretty => new() { Minify = false };
    public static PrinterOptions Compact => new() { Minify = true };
}

/// <summary>
/// Generates JavaScript source text from a NetPack AST. This replaces
/// Acornima's <c>ToJsx()</c> serializer. It is precedence-aware, so it inserts
/// the minimal parentheses required for correctness even for synthetic trees
/// produced by the bundler (which do not carry explicit parenthesis nodes).
/// </summary>
public sealed class JsPrinter
{
    private readonly StringBuilder _sb = new();
    private readonly bool _min;
    private readonly bool _escapeSeparators;
    private int _indent;

    // Source-map state (only tracked when a builder is attached). A part of the output
    // does not know its position yet, so it just takes notes.
    private readonly SourceMapBuilder? _map;
    private readonly List<Mapping>? _mappings;
    private readonly bool _tracks;
    private readonly Stack<SourceFile> _sources = new();
    private int _genLine;
    private int _genColumn;

    // Set within the initializer of a `for` statement, where a bare `in` would turn
    // the head into that of a `for…in`.
    private bool _noIn;

    // What follows the operands that are being printed, see `PrintBinaryLike`.
    private readonly Stack<(TokenKind Operator, Expression Right)> _pending = new();

    public JsPrinter(PrinterOptions options = default, SourceMapBuilder? map = null)
    {
        _min = options.Minify;
        _escapeSeparators = options.EscapeSeparators;
        _map = map;
        _tracks = map is not null;
    }

    private readonly record struct Mapping(int Line, int Column, SourceFile Source, int SourceLine, int SourceColumn);

    // Prints a part of what the given printer is about to print.
    private JsPrinter(JsPrinter parent)
    {
        _min = parent._min;
        _escapeSeparators = parent._escapeSeparators;
        _indent = parent._indent;
        _tracks = parent._tracks;
        _mappings = _tracks ? [] : null;
    }

    public static string Print(Node node, PrinterOptions options = default)
        => PrintText(node, options).ToString();

    /// <summary>The same without making a string of it, for those who do not need one. A
    /// bundle can have many megabytes.</summary>
    internal static StringBuilder PrintText(Node node, PrinterOptions options, SourceMapBuilder? map = null)
    {
        var printer = new JsPrinter(options, map);
        printer.Emit(node);
        return printer._sb;
    }

    /// <summary>Prints and simultaneously fills <paramref name="map"/> with a
    /// source map for the generated output.</summary>
    public static string Print(Node node, PrinterOptions options, SourceMapBuilder map)
        => PrintText(node, options, map).ToString();

    private void Emit(Node node)
    {
        switch (node)
        {
            case SourceFile file:
                PrintStatements(file.Body, topLevel: true);
                break;
            case Statement statement:
                PrintStatement(statement);
                break;
            case Expression expression:
                PrintExpression(expression, Prec.Sequence);
                break;
            default:
                _sb.Append(JsPrinter.Print(WrapUnknown(node)));
                break;
        }
    }

    private static Expression WrapUnknown(Node node) => node as Expression ?? new Raw(string.Empty);

    // -- output primitives -------------------------------------------------

    private void Write(string text)
    {
        _sb.Append(text);
        if (_tracks) Advance(text);
    }

    private void Write(char c)
    {
        _sb.Append(c);
        if (_tracks)
        {
            if (c == '\n') { _genLine++; _genColumn = 0; }
            else _genColumn++;
        }
    }

    /// <summary>
    /// Writes a token that would mean something else right after certain characters,
    /// and keeps it apart from them: <c>- -x</c> is no decrement, <c>a / /b/</c> no
    /// comment and <c>a &lt; !--b</c> no (legacy) HTML comment.
    /// </summary>
    private void WriteSeparated(string text)
    {
        if (_sb.Length > 0 && text.Length > 0)
        {
            var last = _sb[^1];
            var first = text[0];

            if ((last == first && first is '+' or '-' or '/')
                || (last == '!' && text == "--" && _sb.Length > 1 && _sb[^2] == '<'))
            {
                Write(' ');
            }
        }

        Write(text);
    }

    private void Advance(string text)
    {
        foreach (var c in text)
        {
            if (c == '\n') { _genLine++; _genColumn = 0; }
            else _genColumn++;
        }
    }

    private void Space()
    {
        if (!_min) Write(' ');
    }

    private void SpaceOrNewLine()
    {
        if (_min) return;
        NewLine();
    }

    private void NewLine()
    {
        if (_min)
        {
            return;
        }
        Write('\n');
        for (var i = 0; i < _indent; i++)
        {
            Write("  ");
        }
    }

    private void Semicolon()
    {
        Write(';');
    }

    /// <summary>Records a source-map segment for <paramref name="node"/> at the
    /// current generated position, attributing it to the source currently on the
    /// stack (a module factory body). Skips synthetic nodes (empty span).</summary>
    private void Mark(Node node)
    {
        if (!_tracks || _sources.Count == 0 || node.End <= node.Start)
        {
            return;
        }
        var source = _sources.Peek();
        if (source.Source.Length == 0 || node.Start >= source.Source.Length)
        {
            return;
        }
        var (line, column) = source.GetLineColumn(node.Start);
        AddMapping(new Mapping(_genLine, _genColumn, source, line, column));
    }

    private void AddMapping(Mapping mapping)
    {
        _mappings?.Add(mapping);
        _map?.AddMapping(mapping.Line, mapping.Column, mapping.Source, mapping.SourceLine, mapping.SourceColumn);
    }

    /// <summary>Appends what has been printed on its own, as if it was printed here.</summary>
    private void Append(JsPrinter part)
    {
        _sb.Append(part._sb);

        if (!_tracks)
        {
            return;
        }

        foreach (var mapping in part._mappings!)
        {
            AddMapping(mapping with
            {
                Line = _genLine + mapping.Line,
                Column = mapping.Line == 0 ? _genColumn + mapping.Column : mapping.Column,
            });
        }

        _genColumn = part._genLine == 0 ? _genColumn + part._genColumn : part._genColumn;
        _genLine += part._genLine;
    }

    // -- statements --------------------------------------------------------

    private void PrintStatements(IList<Statement> body, bool topLevel)
    {
        for (var i = 0; i < body.Count; i++)
        {
            if (body[i] is EmptyStatement)
            {
                continue;
            }
            if (i > 0)
            {
                NewLine();
            }
            PrintStatement(body[i]);
        }
    }

    private void PrintStatementOnNewStack(Statement statement) => StackGuard.Continue(() => PrintStatement(statement));

    private void PrintExpressionOnNewStack(Expression expression) => StackGuard.Continue(() => PrintExpressionCore(expression));

    private void PrintStatement(Statement statement)
    {
        if (StackGuard.IsLow)
        {
            PrintStatementOnNewStack(statement);
            return;
        }

        Mark(statement);
        switch (statement)
        {
            case EmptyStatement:
                break;
            case DebuggerStatement:
                Write("debugger");
                Semicolon();
                break;
            case ExpressionStatement s:
                PrintExpressionStatement(s);
                break;
            case BlockStatement s:
                PrintBlock(s);
                break;
            case VariableStatement s:
                PrintVariableStatement(s);
                Semicolon();
                break;
            case FunctionDeclaration s:
                PrintFunction(s.Id, s.Parameters, s.Body, s.Async, s.Generator, isDeclaration: true);
                break;
            case ClassDeclaration s:
                PrintClass(s.Decorators, s.Id, s.SuperClass, s.Body);
                break;
            case ReturnStatement s:
                Write("return");
                if (s.Argument is not null)
                {
                    Write(' ');
                    PrintExpression(s.Argument, Prec.Sequence);
                }
                Semicolon();
                break;
            case IfStatement s:
                PrintIf(s);
                break;
            case ForStatement s:
                PrintFor(s);
                break;
            case ForInStatement s:
                PrintForIn(s);
                break;
            case ForOfStatement s:
                PrintForOf(s);
                break;
            case WhileStatement s:
                Write("while");
                Space();
                Write('(');
                PrintExpression(s.Test, Prec.Sequence);
                Write(')');
                PrintBody(s.Body);
                break;
            case DoWhileStatement s:
                Write("do");
                PrintBody(s.Body, afterKeyword: true);
                SpaceOrNewLine();
                Write("while");
                Space();
                Write('(');
                PrintExpression(s.Test, Prec.Sequence);
                Write(')');
                Semicolon();
                break;
            case ThrowStatement s:
                Write("throw ");
                PrintExpression(s.Argument, Prec.Sequence);
                Semicolon();
                break;
            case TryStatement s:
                PrintTry(s);
                break;
            case SwitchStatement s:
                PrintSwitch(s);
                break;
            case BreakStatement s:
                Write("break");
                if (s.Label is not null) Write(" " + s.Label);
                Semicolon();
                break;
            case ContinueStatement s:
                Write("continue");
                if (s.Label is not null) Write(" " + s.Label);
                Semicolon();
                break;
            case LabeledStatement s:
                Write(s.Label);
                Write(':');
                Space();
                if (s.Body is EmptyStatement) Semicolon();
                else PrintStatement(s.Body);
                break;
            case ImportDeclaration s when s.TypeOnly:
                // `import type ...` — type-only, erased entirely.
                break;
            case ImportDeclaration s:
                PrintImportDeclaration(s);
                break;
            case ExportNamedDeclaration s when s.TypeOnly || s.Declaration is TypeOnlyDeclaration:
                // `export type { ... }` — type-only, erased entirely.
                break;
            case ExportNamedDeclaration s:
                PrintExportNamed(s);
                break;
            case ExportDefaultDeclaration s:
                PrintExportDefault(s);
                break;
            case ExportAllDeclaration s:
                PrintExportAll(s);
                break;
            case TypeOnlyDeclaration:
                // Erased TypeScript declaration — emits nothing.
                break;
            default:
                // Unknown statement: best-effort, avoid crashing the build.
                break;
        }
    }

    private void PrintExpressionStatement(ExpressionStatement s)
    {
        // Guard against a statement that would be misparsed if it began with
        // `{`, `function`, or `class`.
        var needsParens = StartsWithProblematicToken(s.Expression);
        if (needsParens) Write('(');
        PrintExpression(s.Expression, Prec.Sequence);
        if (needsParens) Write(')');
        Semicolon();
    }

    // True when the expression's *leftmost* token is `{`, `function` or `class`,
    // which would make an expression statement be misparsed as a block or a
    // (nameless) declaration. This must follow the left spine of the expression,
    // e.g. the callee of an IIFE `(function(){})()` or the object of `{}.foo`.
    private static bool StartsWithProblematicToken(Expression e)
        => FirstOperand(e) is ObjectExpression or FunctionExpression or ClassExpression;

    /// <summary>Follows the left spine of an expression to the operand whose text comes
    /// first. The spine of generated code can be very long, hence the loop.</summary>
    private static Expression FirstOperand(Expression e)
    {
        while (true)
        {
            var next = e switch
            {
                // The printer strips parentheses and relies on precedence to re-add them,
                // so a parenthesized function/object/class is still leftmost here.
                ParenthesizedExpression p => p.Expression,
                CallExpression c => c.Callee,
                MemberExpression m => m.Object,
                BinaryExpression b => b.Left,
                LogicalExpression l => l.Left,
                AssignmentExpression a => a.Left as Expression,
                ConditionalExpression c => c.Test,
                SequenceExpression s => s.Expressions.Count > 0 ? s.Expressions[0] : null,
                TaggedTemplateExpression t => t.Tag,
                UpdateExpression u => u.Prefix ? null : u.Argument,
                _ => null, // e.g. `new`, which begins with the keyword
            };

            if (next is null)
            {
                return e;
            }

            e = next;
        }
    }

    private void PrintBlock(BlockStatement block)
    {
        // A factory body carries its module's source; make it the current source
        // for mappings emitted while the block is printed.
        var pushed = _tracks && block.Source is not null;
        if (pushed) _sources.Push(block.Source!);

        Write('{');
        if (block.Body.Count == 0)
        {
            Write('}');
            if (pushed) _sources.Pop();
            return;
        }
        _indent++;
        foreach (var statement in block.Body.Each())
        {
            if (statement is EmptyStatement) continue;
            NewLine();
            PrintStatement(statement);
        }
        _indent--;
        NewLine();
        Write('}');

        if (pushed) _sources.Pop();
    }

    /// <summary>Prints a statement as the body of a control-flow construct.
    /// <paramref name="afterKeyword"/> must be set when the body directly follows a
    /// word keyword (<c>else</c>, <c>do</c>) rather than a <c>)</c>, so compact
    /// output inserts the space that keeps <c>else throw</c> from becoming
    /// <c>elsethrow</c>.</summary>
    private void PrintBody(Statement body, bool afterKeyword = false)
    {
        if (body is BlockStatement block)
        {
            Space();
            PrintBlock(block);
        }
        else if (body is EmptyStatement)
        {
            Semicolon();
        }
        else
        {
            if (afterKeyword && _min)
            {
                Write(' ');
            }
            _indent++;
            NewLine();
            PrintStatement(body);
            _indent--;
        }
    }

    private void PrintVariableStatement(VariableStatement s)
    {
        Write(s.DeclarationKind switch
        {
            VariableKind.Var => "var",
            VariableKind.Let => "let",
            _ => "const",
        });
        Write(' ');
        for (var i = 0; i < s.Declarations.Count; i++)
        {
            if (i > 0)
            {
                Write(',');
                Space();
            }
            var d = s.Declarations[i];
            PrintBindingTarget(d.Id);
            if (d.Init is not null)
            {
                Space();
                Write('=');
                Space();
                PrintExpression(d.Init, Prec.Assignment);
            }
        }
    }

    private void PrintIf(IfStatement s)
    {
        Write("if");
        Space();
        Write('(');
        PrintExpression(s.Test, Prec.Sequence);
        Write(')');
        if (s.Alternate is not null && EndsWithOpenIf(s.Consequent))
        {
            // Without the braces the `else` would belong to the inner `if`.
            PrintBody(new BlockStatement(new List<Statement> { s.Consequent }));
        }
        else
        {
            PrintBody(s.Consequent);
        }
        if (s.Alternate is not null)
        {
            SpaceOrNewLine();
            Write("else");
            if (s.Alternate is IfStatement)
            {
                Write(' ');
                PrintStatement(s.Alternate);
            }
            else
            {
                PrintBody(s.Alternate, afterKeyword: true);
            }
        }
    }

    private static bool EndsWithOpenIf(Statement? statement)
    {
        while (true)
        {
            switch (statement)
            {
                case IfStatement { Alternate: null }: return true;
                case IfStatement s: statement = s.Alternate; break;
                case ForStatement s: statement = s.Body; break;
                case ForInStatement s: statement = s.Body; break;
                case ForOfStatement s: statement = s.Body; break;
                case WhileStatement s: statement = s.Body; break;
                case LabeledStatement s: statement = s.Body; break;
                default: return false;
            }
        }
    }

    private void PrintFor(ForStatement s)
    {
        Write("for");
        Space();
        Write('(');
        var outerNoIn = _noIn;
        _noIn = true;
        if (s.Init is VariableStatement vs) PrintVariableStatement(vs);
        else if (s.Init is Expression e) PrintExpression(e, Prec.Sequence);
        _noIn = outerNoIn;
        Semicolon();
        if (s.Test is not null) { Space(); PrintExpression(s.Test, Prec.Sequence); }
        Semicolon();
        if (s.Update is not null) { Space(); PrintExpression(s.Update, Prec.Sequence); }
        Write(')');
        PrintBody(s.Body);
    }

    private void PrintForIn(ForInStatement s)
    {
        Write("for");
        Space();
        Write('(');
        PrintForTarget(s.Left);
        Write(" in ");
        PrintExpression(s.Right, Prec.Sequence);
        Write(')');
        PrintBody(s.Body);
    }

    private void PrintForOf(ForOfStatement s)
    {
        Write("for");
        if (s.Await) Write(" await");
        Space();
        Write('(');
        // `for (async of …` is reserved for the start of an arrow function.
        if (!s.Await && s.Left is Expression left && Unwrap(left) is Identifier { Name: "async" }) Write("(async)");
        else PrintForTarget(s.Left);
        Write(" of ");
        PrintExpression(s.Right, Prec.Assignment);
        Write(')');
        PrintBody(s.Body);
    }

    private void PrintForTarget(Node left)
    {
        if (left is VariableStatement vs) PrintVariableStatement(vs);
        else if (left is Expression e) PrintExpression(e, Prec.Assignment);
        else PrintBindingTarget(left);
    }

    private void PrintTry(TryStatement s)
    {
        Write("try");
        Space();
        PrintBlock(s.Block);
        if (s.Handler is not null)
        {
            Space();
            Write("catch");
            if (s.Handler.Param is not null)
            {
                Space();
                Write('(');
                PrintBindingTarget(s.Handler.Param);
                Write(')');
            }
            Space();
            PrintBlock(s.Handler.Body);
        }
        if (s.Finalizer is not null)
        {
            Space();
            Write("finally");
            Space();
            PrintBlock(s.Finalizer);
        }
    }

    private void PrintSwitch(SwitchStatement s)
    {
        Write("switch");
        Space();
        Write('(');
        PrintExpression(s.Discriminant, Prec.Sequence);
        Write(')');
        Space();
        Write('{');
        _indent++;
        foreach (var c in s.Cases.Each())
        {
            NewLine();
            if (c.Test is not null)
            {
                Write("case ");
                PrintExpression(c.Test, Prec.Sequence);
                Write(':');
            }
            else
            {
                Write("default:");
            }
            _indent++;
            foreach (var st in c.Body.Each())
            {
                if (st is EmptyStatement) continue;
                NewLine();
                PrintStatement(st);
            }
            _indent--;
        }
        _indent--;
        NewLine();
        Write('}');
    }

    // -- module statements -------------------------------------------------

    private void PrintImportDeclaration(ImportDeclaration s)
    {
        Write("import");
        if (s.Specifiers.Count == 0)
        {
            Write(' ');
            PrintString(s.Source.Value);
            PrintAttributes(s.Attributes);
            Semicolon();
            return;
        }

        Write(' ');
        var wroteNamedOpen = false;
        var first = true;
        foreach (var spec in s.Specifiers.Each())
        {
            switch (spec)
            {
                case ImportSpecifier { TypeOnly: true }:
                    break;
                case ImportDefaultSpecifier def:
                    if (!first) Write(", ");
                    Write(def.Local.Name);
                    first = false;
                    break;
                case ImportNamespaceSpecifier ns:
                    if (!first) Write(", ");
                    Write("* as ");
                    Write(ns.Local.Name);
                    first = false;
                    break;
                case ImportSpecifier named:
                    if (!wroteNamedOpen)
                    {
                        if (!first) Write(", ");
                        Write('{');
                        Space();
                        wroteNamedOpen = true;
                        first = true;
                    }
                    if (!first) Write(", ");
                    PrintModuleName(named.Imported);
                    if (!(named.Imported is Identifier ii && ii.Name == named.Local.Name))
                    {
                        Write(" as ");
                        Write(named.Local.Name);
                    }
                    first = false;
                    break;
            }
        }
        if (wroteNamedOpen)
        {
            Space();
            Write('}');
        }
        else if (first)
        {
            Write("{}"); // only types were imported by name
        }
        Write(" from ");
        PrintString(s.Source.Value);
        PrintAttributes(s.Attributes);
        Semicolon();
    }

    private void PrintAttributes(IReadOnlyList<ImportAttribute> attributes)
    {
        if (attributes.Count == 0)
        {
            return;
        }
        Space();
        Write("with");
        Space();
        Write('{');
        Space();
        for (var i = 0; i < attributes.Count; i++)
        {
            if (i > 0) { Write(','); Space(); }
            if (CharUtil.IsIdentifierName(attributes[i].Name)) Write(attributes[i].Name);
            else PrintString(attributes[i].Name);
            Write(':');
            Space();
            PrintString(attributes[i].Value);
        }
        Space();
        Write('}');
    }

    private void PrintExportNamed(ExportNamedDeclaration s)
    {
        if (s.Declaration is not null)
        {
            Write("export ");
            PrintStatement(s.Declaration);
            return;
        }
        Write("export ");
        Write('{');
        Space();
        var first = true;
        foreach (var spec in s.Specifiers.Each())
        {
            if (spec.TypeOnly) continue;
            if (!first) Write(", ");
            first = false;
            PrintModuleName(spec.Local);
            if (!SameName(spec.Local, spec.Exported))
            {
                Write(" as ");
                PrintModuleName(spec.Exported);
            }
        }
        Space();
        Write('}');
        if (s.Source is not null)
        {
            Write(" from ");
            PrintString(s.Source.Value);
            PrintAttributes(s.Attributes);
        }
        Semicolon();
    }

    private void PrintExportDefault(ExportDefaultDeclaration s)
    {
        Write("export default ");
        if (s.Declaration is Statement statement)
        {
            PrintStatement(statement);
        }
        else if (s.Declaration is Expression expression)
        {
            // Starting with one of these keywords it would be read as a declaration.
            var needsParens = FirstOperand(expression) is FunctionExpression or ClassExpression;
            if (needsParens) Write('(');
            PrintExpression(expression, Prec.Assignment);
            if (needsParens) Write(')');
            Semicolon();
        }
    }

    private void PrintExportAll(ExportAllDeclaration s)
    {
        Write("export * ");
        if (s.Exported is not null)
        {
            Write("as ");
            Write(s.Exported.Name);
            Write(' ');
        }
        Write("from ");
        PrintString(s.Source.Value);
        PrintAttributes(s.Attributes);
        Semicolon();
    }

    private void PrintModuleName(Node node)
    {
        if (node is StringLiteral str) PrintString(str.Value);
        else if (node is Identifier id) Write(id.Name);
    }

    private static bool SameName(Node a, Node b)
        => a is Identifier ia && b is Identifier ib && ia.Name == ib.Name;

    // -- expressions -------------------------------------------------------

    private static Expression Unwrap(Expression expression)
    {
        while (expression is ParenthesizedExpression paren)
        {
            expression = paren.Expression;
        }

        return expression;
    }

    private void PrintExpression(Expression expression, Prec minPrecedence)
    {
        // Drop explicit parenthesis nodes; precedence re-inserts the minimal
        // parentheses required, which keeps synthetic (bundler-built) trees
        // correct too.
        expression = Unwrap(expression);
        Mark(expression);
        var precedence = ExpressionPrecedence(expression);
        var wrap = precedence < minPrecedence
            || (_noIn && expression is BinaryExpression { Operator: TokenKind.InKeyword });
        if (wrap) Write('(');
        PrintExpressionCore(expression);
        if (wrap) Write(')');
    }

    private void PrintExpressionCore(Expression expression)
    {
        if (StackGuard.IsLow)
        {
            PrintExpressionOnNewStack(expression);
            return;
        }

        switch (expression)
        {
            case Identifier e: Write(e.Name); break;
            case PrivateIdentifier e: Write(e.Name); break;
            case NumericLiteral e: WriteSeparated(GetNumber(e.Raw)); break;
            case BigIntLiteral e: Write(e.Raw); break;
            case StringLiteral e: PrintString(e.Value); break;
            case BooleanLiteral e: Write(e.Value ? "true" : "false"); break;
            case NullLiteral: Write("null"); break;
            case RegExpLiteral e: WriteSeparated(e.Raw); break;
            case ThisExpression: Write("this"); break;
            case SuperExpression: Write("super"); break;
            case Raw e: WriteSeparated(e.Text); break;
            case MetaProperty e: Write(e.Meta); Write('.'); Write(e.Property); break;
            case TemplateLiteral e: PrintTemplate(e); break;
            case TaggedTemplateExpression e: PrintChainHead(e.Tag); PrintTemplate(e.Quasi, tagged: true); break;
            case ArrayExpression e: PrintArray(e); break;
            case ObjectExpression e: PrintObject(e); break;
            case SpreadElement e: Write("..."); PrintExpression(e.Argument, Prec.Assignment); break;
            case ParenthesizedExpression e: PrintExpressionCore(e.Expression); break;
            case SequenceExpression e: PrintSequence(e); break;
            case AssignmentExpression e: PrintAssignment(e); break;
            case ConditionalExpression e: PrintConditional(e); break;
            case LogicalExpression e: PrintBinaryLike(e.Operator, e.Left, e.Right); break;
            case BinaryExpression e: PrintBinaryLike(e.Operator, e.Left, e.Right); break;
            case UnaryExpression e: PrintUnary(e); break;
            case UpdateExpression e: PrintUpdate(e); break;
            case MemberExpression e: PrintMember(e); break;
            case CallExpression e: PrintCall(e); break;
            case NewExpression e: PrintNew(e); break;
            case ImportExpression e: Write("import"); PrintArguments(e.Options is null ? [e.Source] : [e.Source, e.Options]); break;
            case AwaitExpression e: Write("await "); PrintExpression(e.Argument, Prec.Unary); break;
            case YieldExpression e: PrintYield(e); break;
            case FunctionExpression e: PrintFunction(e.Id, e.Parameters, e.Body, e.Async, e.Generator, isDeclaration: false); break;
            case ArrowFunctionExpression e: PrintArrow(e); break;
            case ClassExpression e: PrintClass(e.Decorators, e.Id, e.SuperClass, e.Body); break;
            case JsxElement e: PrintJsxElement(e); break;
            case JsxFragment e: PrintJsxFragment(e); break;
            default: break;
        }
    }

    private void PrintSequence(SequenceExpression e)
    {
        var first = true;
        foreach (var expression in e.Expressions.Each())
        {
            if (expression is null) continue; // never emit a stray comma
            if (!first) { Write(','); Space(); }
            first = false;
            PrintExpression(expression, Prec.Assignment);
        }
    }

    private void PrintAssignment(AssignmentExpression e)
    {
        PrintExpression(e.Left, Prec.Call);
        Space();
        Write(OperatorText(e.Operator));
        Space();
        PrintExpression(e.Right, Prec.Assignment);
    }

    private void PrintConditional(ConditionalExpression e)
    {
        PrintExpression(e.Test, Prec.Coalesce);
        Space();
        Write('?');
        Space();
        PrintExpression(e.Consequent, Prec.Assignment);
        Space();
        Write(':');
        Space();
        PrintExpression(e.Alternate, Prec.Assignment);
    }

    private void PrintBinaryLike(TokenKind op, Expression left, Expression right)
    {
        // A chain such as `a + b + c + …` nests to the left and can be thousands of
        // operators deep in generated code, so it is unrolled rather than recursed.
        var outer = _pending.Count;

        while (true)
        {
            var operand = Unwrap(left);
            var (nestedOp, nestedLeft, nestedRight) = operand switch
            {
                BinaryExpression b => (b.Operator, b.Left, b.Right),
                LogicalExpression l => (l.Operator, l.Left, l.Right),
                _ => (TokenKind.Unknown, null, null),
            };

            if (nestedLeft is null || nestedRight is null
                || BinaryInfo(nestedOp).Precedence < OperandPrecedence(op, operand, isLeft: true)
                || (_noIn && nestedOp == TokenKind.InKeyword))
            {
                break;
            }

            Mark(operand);
            _pending.Push((op, right));
            (op, left, right) = (nestedOp, nestedLeft, nestedRight);
        }

        PrintExpression(left, OperandPrecedence(op, Unwrap(left), isLeft: true));

        while (true)
        {
            var text = OperatorText(op);
            var word = IsWordOperator(op);
            if (word) Write(' '); else Space();
            Write(text);
            if (word) Write(' '); else Space();
            PrintExpression(right, OperandPrecedence(op, Unwrap(right), isLeft: false));

            if (_pending.Count == outer)
            {
                break;
            }

            (op, right) = _pending.Pop();
        }
    }

    /// <summary>The precedence that an operand of <paramref name="op"/> needs to go
    /// without parentheses.</summary>
    private static Prec OperandPrecedence(TokenKind op, Expression operand, bool isLeft)
    {
        switch (op)
        {
            case TokenKind.AsteriskAsterisk:
                // Right-associative; and `-a ** b` is not allowed at all.
                return isLeft ? Prec.Postfix : Prec.Exponent;
            case TokenKind.QuestionQuestion:
                // May not be mixed with `||` and `&&`.
                return isLeft && operand is LogicalExpression { Operator: TokenKind.QuestionQuestion } ? Prec.Coalesce : Prec.BitOr;
            default:
                var precedence = BinaryInfo(op).Precedence;
                return isLeft ? precedence : precedence + 1;
        }
    }

    private void PrintUnary(UnaryExpression e)
    {
        WriteSeparated(OperatorText(e.Operator));
        if (IsWordOperator(e.Operator)) Write(' ');
        PrintExpression(e.Argument, Prec.Unary);
    }

    private void PrintUpdate(UpdateExpression e)
    {
        if (e.Prefix)
        {
            WriteSeparated(OperatorText(e.Operator));
            PrintExpression(e.Argument, Prec.Unary);
        }
        else
        {
            PrintExpression(e.Argument, Prec.Postfix);
            Write(OperatorText(e.Operator));
        }
    }

    /// <summary>
    /// Prints what a member access or a call applies to. Parentheses are significant
    /// after an optional chain: in <c>(a?.b).c</c> they end the part that is skipped
    /// when <c>a</c> is missing.
    /// </summary>
    private void PrintChainHead(Expression head)
    {
        var needsParens = head is ParenthesizedExpression && IsOptionalChain(Unwrap(head));
        if (needsParens) Write('(');
        PrintExpression(head, Prec.Call);
        if (needsParens) Write(')');
    }

    private static bool IsOptionalChain(Expression expression)
    {
        while (true)
        {
            switch (expression)
            {
                case MemberExpression m when !m.Optional: expression = m.Object; break;
                case CallExpression c when !c.Optional: expression = c.Callee; break;
                default: return expression is MemberExpression or CallExpression;
            }
        }
    }

    private void PrintMember(MemberExpression e)
    {
        // `1.x` would be read as a number with a fraction.
        var needsParens = !e.Computed && Unwrap(e.Object) is NumericLiteral number && IsPlainInteger(number.Raw);
        if (needsParens) Write('(');
        PrintChainHead(e.Object);
        if (needsParens) Write(')');
        if (e.Computed)
        {
            if (e.Optional) Write("?.");
            Write('[');
            if (e.Property is Expression pe) PrintExpression(pe, Prec.Sequence);
            Write(']');
        }
        else
        {
            Write(e.Optional ? "?." : ".");
            if (e.Property is Identifier id) Write(id.Name);
            else if (e.Property is PrivateIdentifier pid) Write(pid.Name);
        }
    }

    /// <summary>
    /// Provides the text of a number. Those with a leading zero (<c>010</c> is 8, and
    /// <c>09</c> is 9) are only allowed in a script, but the module they come from may
    /// become a part of an ES module.
    /// </summary>
    private static string GetNumber(string raw)
    {
        if (raw.Length < 2 || raw[0] != '0' || !CharUtil.IsDecimalDigit(raw[1]))
        {
            return raw;
        }

        if (raw.AsSpan().ContainsAnyExceptInRange('0', '7'))
        {
            return raw.TrimStart('0');
        }

        var value = raw.Aggregate(0.0, (sum, digit) => (sum * 8) + (digit - '0'));
        return value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool IsPlainInteger(string text)
    {
        foreach (var c in text)
        {
            if (!CharUtil.IsDecimalDigit(c) && c != '_') return false;
        }

        return true;
    }

    private void PrintCall(CallExpression e)
    {
        PrintChainHead(e.Callee);
        if (e.Optional) Write("?.");
        PrintArguments(e.Arguments);
    }

    private void PrintNew(NewExpression e)
    {
        Write("new ");
        // `new` takes the first argument list it finds, so a callee that contains a call
        // must be parenthesized: `new (f().x)()`.
        var needsParens = ContainsCall(e.Callee);
        if (needsParens) Write('(');
        PrintExpression(e.Callee, needsParens ? Prec.Sequence : Prec.Call);
        if (needsParens) Write(')');
        PrintArguments(e.Arguments);
    }

    private static bool ContainsCall(Expression callee)
    {
        while (true)
        {
            switch (callee)
            {
                case ParenthesizedExpression p: callee = p.Expression; break;
                case MemberExpression { Optional: false } m: callee = m.Object; break;
                case TaggedTemplateExpression t: callee = t.Tag; break;
                case Raw raw: return raw.Text.Contains('(');
                default: return callee is CallExpression or ImportExpression or MemberExpression;
            }
        }
    }

    private void PrintArguments(IList<Expression> args)
    {
        Write('(');
        var first = true;
        foreach (var arg in args.Each())
        {
            if (arg is null) continue; // never emit a stray comma
            if (!first) { Write(','); Space(); }
            first = false;
            PrintExpression(arg, Prec.Assignment);
        }
        Write(')');
    }

    private void PrintYield(YieldExpression e)
    {
        Write("yield");
        if (e.Delegated) Write('*');
        if (e.Argument is not null)
        {
            Write(' ');
            PrintExpression(e.Argument, Prec.Assignment);
        }
    }

    private void PrintArray(ArrayExpression e)
    {
        Write('[');
        for (var i = 0; i < e.Elements.Count; i++)
        {
            if (i > 0) { Write(','); Space(); }
            if (e.Elements[i] is Expression el) PrintExpression(el, Prec.Assignment);
        }
        // A trailing comma is ignored, i.e. a hole at the end needs one of its own.
        if (e.Elements.Count > 0 && e.Elements[^1] is null) Write(',');
        Write(']');
    }

    private void PrintObject(ObjectExpression e)
    {
        if (e.Properties.Count == 0)
        {
            Write("{}");
            return;
        }
        Write('{');
        Space();
        if (ModuleRegistry.Is(e))
        {
            PrintModules(e.Properties);
            Space();
            Write('}');
            return;
        }
        var first = true;
        foreach (var member in e.Properties.Each())
        {
            // Only Property / SpreadElement render; skipping anything else keeps
            // us from emitting a separator with no member after it.
            if (member is not (SpreadElement or Property)) continue;
            if (!first) { Write(','); Space(); }
            first = false;
            PrintObjectMember(member);
        }
        Space();
        Write('}');
    }

    /// <summary>Prints the modules of a bundle, several of them at the same time.</summary>
    private void PrintModules(IList<Node> modules)
    {
        var parts = WorkRanges.Run(WorkRanges.Split(modules, ModuleRegistry.GetWeight), range =>
        {
            var part = new JsPrinter(this);

            for (var i = range.Start.Value; i < range.End.Value; i++)
            {
                if (i > 0)
                {
                    part.Write(',');
                    part.Space();
                }

                part.PrintObjectMember(modules[i]);
            }

            return part;
        });

        foreach (var part in parts)
        {
            Append(part);
        }
    }

    private void PrintObjectMember(Node member)
    {
        if (member is SpreadElement spread)
        {
            Write("...");
            PrintExpression(spread.Argument, Prec.Assignment);
            return;
        }
        if (member is not Property p)
        {
            return;
        }

        if (p.PropertyKind is PropertyKind.Get or PropertyKind.Set && p.Value is FunctionExpression accessor)
        {
            Write(p.PropertyKind == PropertyKind.Get ? "get " : "set ");
            PrintPropertyKey(p.Key, p.Computed);
            PrintFunctionTail(accessor.Parameters, accessor.Body);
            return;
        }

        if (p.Method && p.Value is FunctionExpression method)
        {
            if (method.Async) Write("async ");
            if (method.Generator) Write('*');
            PrintPropertyKey(p.Key, p.Computed);
            PrintFunctionTail(method.Parameters, method.Body);
            return;
        }

        if (p.Shorthand)
        {
            // Plain shorthand (`{ a }`) stores the key identifier as its own
            // value. A *different* value means a destructuring default such as
            // `{ a = 1 }` or `{ a = b }`, which must keep the `= value` form —
            // printing it as `{ a: 1 }` (or dropping it) is invalid pattern syntax.
            PrintPropertyKey(p.Key, p.Computed);
            if (p.Value is Expression shorthandValue && !ReferenceEquals(p.Key, shorthandValue))
            {
                Space();
                Write('=');
                Space();
                PrintExpression(shorthandValue, Prec.Assignment);
            }
            return;
        }

        PrintPropertyKey(p.Key, p.Computed);
        Write(':');
        Space();
        if (p.Value is Expression value) PrintExpression(value, Prec.Assignment);
    }

    private void PrintPropertyKey(Node key, bool computed)
    {
        if (computed)
        {
            Write('[');
            if (key is Expression e) PrintExpression(e, Prec.Assignment);
            Write(']');
            return;
        }
        switch (key)
        {
            case Identifier id: Write(id.Name); break;
            case PrivateIdentifier pid: Write(pid.Name); break;
            case StringLiteral str: PrintString(str.Value); break;
            case NumericLiteral num: Write(GetNumber(num.Raw)); break;
            default:
                if (key is Expression e) PrintExpression(e, Prec.Assignment);
                break;
        }
    }

    // -- functions / classes ----------------------------------------------

    private void PrintFunction(Identifier? id, IList<Parameter> parameters, BlockStatement body, bool async, bool generator, bool isDeclaration)
    {
        if (async) Write("async ");
        Write("function");
        if (generator) Write('*');
        if (id is not null) { Write(' '); Write(id.Name); }
        else if (!generator) Write(' ');
        PrintParameters(parameters);
        Space();
        PrintBlock(body);
    }

    private void PrintFunctionTail(IList<Parameter> parameters, BlockStatement body)
    {
        PrintParameters(parameters);
        Space();
        PrintBlock(body);
    }

    private void PrintParameters(IList<Parameter> parameters)
    {
        Write('(');
        var first = true;
        foreach (var p in parameters.Each())
        {
            if (p is null) continue; // never emit a stray comma
            if (!first) { Write(','); Space(); }
            first = false;
            if (p.Rest) Write("...");
            PrintBindingTarget(p.Pattern);
            if (p.Initializer is not null)
            {
                Space();
                Write('=');
                Space();
                PrintExpression(p.Initializer, Prec.Assignment);
            }
        }
        Write(')');
    }

    private void PrintArrow(ArrowFunctionExpression e)
    {
        if (e.Async) Write("async ");
        // Always parenthesize the parameter list for simplicity and safety.
        PrintParameters(e.Parameters);
        Space();
        Write("=>");
        Space();

        // Unwrap any redundant parentheses the source placed around the body; we
        // re-add them below only where they are semantically required.
        var body = e.Body;
        while (body is ParenthesizedExpression paren)
        {
            body = paren.Expression;
        }

        if (body is BlockStatement block)
        {
            PrintBlock(block);
        }
        else if (body is Expression expr)
        {
            // A concise body that begins with `{` (an object literal, or a larger
            // expression starting with one) must be parenthesized, otherwise it is
            // parsed as a block statement — `() => ({ a: 1 })`, not `() => { a: 1 }`.
            var needsParens = StartsWithProblematicToken(expr);
            if (needsParens) Write('(');
            PrintExpression(expr, Prec.Assignment);
            if (needsParens) Write(')');
        }
    }

    private void PrintDecorator(Decorator decorator)
    {
        // Apart from names and one call at the end everything has to be in parentheses.
        var target = Unwrap(decorator.Expression);

        if (target is CallExpression { Optional: false } call)
        {
            target = Unwrap(call.Callee);
        }

        while (target is MemberExpression { Computed: false, Optional: false } member)
        {
            target = Unwrap(member.Object);
        }

        var isSimple = target is Identifier;
        Write('@');
        if (!isSimple) Write('(');
        PrintExpression(decorator.Expression, isSimple ? Prec.Call : Prec.Sequence);
        if (!isSimple) Write(')');
    }

    private void PrintClass(IList<Decorator> decorators, Identifier? id, Expression? superClass, ClassBody body)
    {
        foreach (var d in decorators.Each())
        {
            PrintDecorator(d);
            if (_min) Write(' '); else NewLine();
        }
        Write("class");
        if (id is not null) { Write(' '); Write(id.Name); }
        if (superClass is not null)
        {
            Write(" extends ");
            PrintExpression(superClass, Prec.Call);
        }
        Space();
        PrintClassBody(body);
    }

    private void PrintClassBody(ClassBody body)
    {
        Write('{');
        if (body.Members.Count == 0)
        {
            Write('}');
            return;
        }
        _indent++;
        foreach (var member in body.Members.Each())
        {
            NewLine();
            PrintClassMember(member);
        }
        _indent--;
        NewLine();
        Write('}');
    }

    private void PrintClassMember(Node member)
    {
        switch (member)
        {
            case StaticBlock sb:
                Write("static");
                Space();
                Write('{');
                _indent++;
                foreach (var st in sb.Body.Each())
                {
                    if (st is EmptyStatement) continue;
                    NewLine();
                    PrintStatement(st);
                }
                _indent--;
                NewLine();
                Write('}');
                break;
            case MethodDefinition m:
                foreach (var d in m.Decorators.Each()) { PrintDecorator(d); Write(' '); }
                if (m.Static) Write("static ");
                if (m.Value.Async) Write("async ");
                if (m.Value.Generator) Write('*');
                if (m.MethodKind == MethodKind.Get) Write("get ");
                if (m.MethodKind == MethodKind.Set) Write("set ");
                PrintPropertyKey(m.Key, m.Computed);
                PrintFunctionTail(m.Value.Parameters, m.Value.Body);
                break;
            case PropertyDefinition f:
                foreach (var d in f.Decorators.Each()) { PrintDecorator(d); Write(' '); }
                if (f.Static) Write("static ");
                if (f.Accessor) Write("accessor ");
                PrintPropertyKey(f.Key, f.Computed);
                if (f.Value is not null)
                {
                    Space();
                    Write('=');
                    Space();
                    PrintExpression(f.Value, Prec.Assignment);
                }
                Semicolon();
                break;
        }
    }

    private void PrintBindingTarget(Node target)
    {
        switch (target)
        {
            case Identifier id: Write(id.Name); break;
            case ObjectExpression obj: PrintObject(obj); break;
            case ArrayExpression arr: PrintArray(arr); break;
            case AssignmentExpression assign:
                PrintExpression(assign.Left, Prec.Call);
                Space(); Write('='); Space();
                PrintExpression(assign.Right, Prec.Assignment);
                break;
            case Expression e: PrintExpression(e, Prec.Assignment); break;
        }
    }

    // -- templates / strings ----------------------------------------------

    private void PrintTemplate(TemplateLiteral e, bool tagged = false)
    {
        Write('`');
        for (var i = 0; i < e.Quasis.Count; i++)
        {
            // A tag function also gets to see the text as it was written.
            Write(tagged ? e.Quasis[i].Raw : EscapeTemplateChunk(e.Quasis[i].Cooked));
            if (i < e.Expressions.Count)
            {
                Write("${");
                PrintExpression(e.Expressions[i], Prec.Sequence);
                Write('}');
            }
        }
        Write('`');
    }

    private static string EscapeTemplateChunk(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '`': sb.Append("\\`"); break;
                case '\\': sb.Append("\\\\"); break;
                case '$' when i + 1 < text.Length && text[i + 1] == '{': sb.Append("\\$"); break;
                case '\r': sb.Append("\\r"); break; // a raw one is normalized to \n
                default: AppendCharacter(sb, text, i); break;
            }
        }
        return sb.ToString();
    }

    // Writes a character as it is, unless it has no representation in the output: half
    // of a surrogate pair cannot be encoded and would end up as a replacement character.
    private static void AppendCharacter(StringBuilder sb, string text, int index)
    {
        var c = text[index];
        var isLoneSurrogate = char.IsHighSurrogate(c)
            ? index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1])
            : char.IsLowSurrogate(c) && (index == 0 || !char.IsHighSurrogate(text[index - 1]));

        if (isLoneSurrogate || (c < 0x20 && c != '\n'))
        {
            sb.Append("\\u").Append(((int)c).ToString("x4"));
        }
        else
        {
            sb.Append(c);
        }
    }

    // Everything else than these goes into the output as it is: control characters, quotes
    // and backslashes, as well as surrogates (which have to come in pairs).
    private static readonly SearchValues<char> _special = SearchValues.Create(
        [.. Enumerable.Range(0, 0x20).Select(m => (char)m), '"', '\\', .. Enumerable.Range(0xD800, 0x800).Select(m => (char)m)]);

    private void PrintString(string value)
    {
        if (!value.AsSpan().ContainsAny(_special) && !(_escapeSeparators && value.AsSpan().ContainsAny('\u2028', '\u2029')))
        {
            Write('"');
            Write(value);
            Write('"');
            return;
        }

        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            switch (value[i])
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\u2028' when _escapeSeparators: sb.Append("\\u2028"); break;
                case '\u2029' when _escapeSeparators: sb.Append("\\u2029"); break;
                default: AppendCharacter(sb, value, i); break;
            }
        }
        sb.Append('"');
        Write(sb.ToString());
    }

    // -- jsx (rarely reached: the bundler lowers JSX before printing) ------

    private void PrintJsxElement(JsxElement e)
    {
        Write('<');
        PrintJsxName(e.OpeningElement.Name);
        foreach (var attr in e.OpeningElement.Attributes.Each())
        {
            Write(' ');
            PrintJsxAttribute(attr);
        }
        if (e.OpeningElement.SelfClosing)
        {
            Write(" />");
            return;
        }
        Write('>');
        foreach (var child in e.Children.Each())
        {
            PrintJsxChild(child);
        }
        Write("</");
        if (e.ClosingElement is not null) PrintJsxName(e.ClosingElement.Name);
        Write('>');
    }

    private void PrintJsxFragment(JsxFragment e)
    {
        Write("<>");
        foreach (var child in e.Children.Each()) PrintJsxChild(child);
        Write("</>");
    }

    private void PrintJsxChild(Node child)
    {
        switch (child)
        {
            case JsxText t: Write(t.Value); break;
            case JsxExpressionContainer c:
                Write('{');
                if (c.Expression is not null) PrintExpression(c.Expression, Prec.Sequence);
                Write('}');
                break;
            // Not directly, as the check for the remaining stack is in there.
            case JsxElement or JsxFragment: PrintExpressionCore((Expression)child); break;
        }
    }

    private void PrintJsxAttribute(Node attr)
    {
        if (attr is JsxSpreadAttribute spread)
        {
            Write('{');
            Write("...");
            PrintExpression(spread.Argument, Prec.Assignment);
            Write('}');
            return;
        }
        if (attr is JsxAttribute a)
        {
            PrintJsxName(a.Name);
            if (a.Value is StringLiteral str) { Write('='); PrintString(str.Value); }
            else if (a.Value is JsxExpressionContainer c)
            {
                Write("={");
                if (c.Expression is not null) PrintExpression(c.Expression, Prec.Sequence);
                Write('}');
            }
        }
    }

    private void PrintJsxName(JsxName name)
    {
        if (StackGuard.IsLow)
        {
            StackGuard.Continue(static m => m.self.PrintJsxName(m.name), (self: this, name));
            return;
        }

        switch (name)
        {
            case JsxIdentifier id: Write(id.Name); break;
            case JsxMemberExpression m: PrintJsxName(m.Object); Write('.'); Write(m.Property.Name); break;
            case JsxNamespacedName ns: Write(ns.Namespace.Name); Write(':'); Write(ns.Name.Name); break;
        }
    }

    // -- precedence & operators -------------------------------------------

    private enum Prec
    {
        Sequence = 0,
        Assignment = 1,
        Conditional = 2,
        Coalesce = 3,
        LogicalOr = 4,
        LogicalAnd = 5,
        BitOr = 6,
        BitXor = 7,
        BitAnd = 8,
        Equality = 9,
        Relational = 10,
        Shift = 11,
        Additive = 12,
        Multiplicative = 13,
        Exponent = 14,
        Unary = 15,
        Postfix = 16,
        Call = 17,
        Primary = 18,
    }

    private static Prec ExpressionPrecedence(Expression e) => e switch
    {
        SequenceExpression => Prec.Sequence,
        AssignmentExpression => Prec.Assignment,
        ArrowFunctionExpression => Prec.Assignment,
        YieldExpression => Prec.Assignment,
        ConditionalExpression => Prec.Conditional,
        LogicalExpression le => BinaryInfo(le.Operator).Precedence,
        BinaryExpression be => BinaryInfo(be.Operator).Precedence,
        UnaryExpression => Prec.Unary,
        AwaitExpression => Prec.Unary,
        UpdateExpression u => u.Prefix ? Prec.Unary : Prec.Postfix,
        CallExpression => Prec.Call,
        NewExpression ne => ne.Arguments.Count > 0 ? Prec.Call : Prec.Primary,
        MemberExpression => Prec.Call,
        ImportExpression => Prec.Call,
        TaggedTemplateExpression => Prec.Call,
        _ => Prec.Primary,
    };

    private static (Prec Precedence, bool RightAssociative) BinaryInfo(TokenKind op) => op switch
    {
        TokenKind.QuestionQuestion => (Prec.Coalesce, false),
        TokenKind.BarBar => (Prec.LogicalOr, false),
        TokenKind.AmpersandAmpersand => (Prec.LogicalAnd, false),
        TokenKind.Bar => (Prec.BitOr, false),
        TokenKind.Caret => (Prec.BitXor, false),
        TokenKind.Ampersand => (Prec.BitAnd, false),
        TokenKind.EqualsEquals or TokenKind.ExclamationEquals
            or TokenKind.EqualsEqualsEquals or TokenKind.ExclamationEqualsEquals => (Prec.Equality, false),
        TokenKind.LessThan or TokenKind.GreaterThan or TokenKind.LessThanEquals
            or TokenKind.GreaterThanEquals or TokenKind.InstanceOfKeyword or TokenKind.InKeyword => (Prec.Relational, false),
        TokenKind.LessThanLessThan or TokenKind.GreaterThanGreaterThan
            or TokenKind.GreaterThanGreaterThanGreaterThan => (Prec.Shift, false),
        TokenKind.Plus or TokenKind.Minus => (Prec.Additive, false),
        TokenKind.Asterisk or TokenKind.Slash or TokenKind.Percent => (Prec.Multiplicative, false),
        TokenKind.AsteriskAsterisk => (Prec.Exponent, true),
        _ => (Prec.Equality, false),
    };

    private static bool IsWordOperator(TokenKind op) => op switch
    {
        TokenKind.InstanceOfKeyword or TokenKind.InKeyword or TokenKind.TypeOfKeyword
            or TokenKind.VoidKeyword or TokenKind.DeleteKeyword => true,
        _ => false,
    };

    private static string OperatorText(TokenKind op) => op switch
    {
        TokenKind.Plus => "+",
        TokenKind.Minus => "-",
        TokenKind.Asterisk => "*",
        TokenKind.Slash => "/",
        TokenKind.Percent => "%",
        TokenKind.AsteriskAsterisk => "**",
        TokenKind.EqualsEquals => "==",
        TokenKind.ExclamationEquals => "!=",
        TokenKind.EqualsEqualsEquals => "===",
        TokenKind.ExclamationEqualsEquals => "!==",
        TokenKind.LessThan => "<",
        TokenKind.GreaterThan => ">",
        TokenKind.LessThanEquals => "<=",
        TokenKind.GreaterThanEquals => ">=",
        TokenKind.LessThanLessThan => "<<",
        TokenKind.GreaterThanGreaterThan => ">>",
        TokenKind.GreaterThanGreaterThanGreaterThan => ">>>",
        TokenKind.Ampersand => "&",
        TokenKind.Bar => "|",
        TokenKind.Caret => "^",
        TokenKind.AmpersandAmpersand => "&&",
        TokenKind.BarBar => "||",
        TokenKind.QuestionQuestion => "??",
        TokenKind.Exclamation => "!",
        TokenKind.Tilde => "~",
        TokenKind.TypeOfKeyword => "typeof",
        TokenKind.VoidKeyword => "void",
        TokenKind.DeleteKeyword => "delete",
        TokenKind.InstanceOfKeyword => "instanceof",
        TokenKind.InKeyword => "in",
        TokenKind.PlusPlus => "++",
        TokenKind.MinusMinus => "--",
        TokenKind.Equals => "=",
        TokenKind.PlusEquals => "+=",
        TokenKind.MinusEquals => "-=",
        TokenKind.AsteriskEquals => "*=",
        TokenKind.SlashEquals => "/=",
        TokenKind.PercentEquals => "%=",
        TokenKind.AsteriskAsteriskEquals => "**=",
        TokenKind.LessThanLessThanEquals => "<<=",
        TokenKind.GreaterThanGreaterThanEquals => ">>=",
        TokenKind.GreaterThanGreaterThanGreaterThanEquals => ">>>=",
        TokenKind.AmpersandEquals => "&=",
        TokenKind.BarEquals => "|=",
        TokenKind.CaretEquals => "^=",
        TokenKind.AmpersandAmpersandEquals => "&&=",
        TokenKind.BarBarEquals => "||=",
        TokenKind.QuestionQuestionEquals => "??=",
        _ => "?",
    };
}
