namespace NetPack.Syntax;

using System.Collections.Generic;
using NetPack.Syntax.Ast;

/// <summary>
/// JSX parsing. The tokenizer exposes mode-specific scans (JSX text and JSX
/// identifiers with hyphens); the parser drives them by repositioning the
/// scanner at grammar boundaries. This covers elements, fragments, member and
/// namespaced element names, attributes (including spreads and expression
/// containers) and children.
/// </summary>
public sealed partial class Parser
{
    private Expression ParseJsxElementOrFragment()
    {
        var expression = ParseJsxTree();
        _tokenizer.RepositionAfter(_current); // the final '>'
        _current = _tokenizer.Next();
        return expression;
    }

    /// <summary>
    /// Parses an element up to its final <c>&gt;</c>, which is left as the current token:
    /// what comes next is text for a nested element, but code for the outermost one.
    /// </summary>
    private Expression ParseJsxTree()
    {
        // Here, as this is what the children are parsed with.
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(ParseJsxTree);
        }

        var start = _current.Start;
        Advance(); // consume '<' (scanner is now positioned just past it)
        _hasJsx = true;

        // Fragment: <> ... </>
        if (IsJsxTagEnd())
        {
            var fragChildren = ParseJsxChildren();
            // Closing </>
            Expect(TokenKind.LessThan, "'<'");
            Expect(TokenKind.Slash, "'/'");
            return new JsxFragment(fragChildren) { Start = start, End = CloseJsxTag() };
        }

        var name = ParseJsxName();
        SkipTypeArguments(); // <Generic<T> ...>
        if (Check(TokenKind.RegExpLiteral))
        {
            // The slash of `<Generic<T> />` comes after a `>`, which usually is an operator.
            _tokenizer.DiscardErrors(_current.Start); // `<Generic<T>/>` is an unterminated one
            _tokenizer.RepositionAfter(_current);
            _current = new Token(TokenKind.Slash, _current.Start, _current.Start + 1, _current.Line, _current.Column, TokenFlags.None, null);
        }
        var attributes = ParseJsxAttributes();

        if (Check(TokenKind.Slash))
        {
            Advance();
            var end = CloseJsxTag();
            var selfClosing = new JsxOpeningElement(name, attributes, selfClosing: true) { Start = start, End = end };
            return new JsxElement(selfClosing, new List<Node>(), null) { Start = start, End = end };
        }

        var opening = new JsxOpeningElement(name, attributes, selfClosing: false) { Start = start, End = CloseJsxTag() };
        var children = ParseJsxChildren();
        var closing = ParseJsxClosingElement();
        return new JsxElement(opening, children, closing) { Start = start, End = closing.End };
    }

    // A `>` also ends the tag if it was read as part of an operator: `<b>= 5</b>`.
    private bool IsJsxTagEnd() => _current.Kind is TokenKind.GreaterThan or TokenKind.GreaterThanEquals
        or TokenKind.GreaterThanGreaterThan or TokenKind.GreaterThanGreaterThanEquals
        or TokenKind.GreaterThanGreaterThanGreaterThan or TokenKind.GreaterThanGreaterThanGreaterThanEquals;

    /// <summary>Checks for the <c>&gt;</c> of a tag without moving past it. Returns the
    /// position behind it.</summary>
    private int CloseJsxTag()
    {
        if (!IsJsxTagEnd())
        {
            Error("Expected '>'.");
            return _current.Start;
        }

        return _current.Start + 1;
    }

    private JsxName ParseJsxName()
    {
        var first = ReadJsxIdentifier();
        JsxName node = first;

        if (Check(TokenKind.Colon))
        {
            Advance();
            var second = ReadJsxIdentifier();
            return new JsxNamespacedName(first, second) { Start = first.Start, End = second.End };
        }

        while (Check(TokenKind.Dot))
        {
            Advance();
            var property = ReadJsxIdentifier();
            node = new JsxMemberExpression(node, property) { Start = node.Start, End = property.End };
        }

        return node;
    }

    /// <summary>
    /// Reads a single JSX identifier (allowing hyphens) at the current token
    /// position and advances to the token that follows it.
    /// </summary>
    private JsxIdentifier ReadJsxIdentifier()
    {
        _tokenizer.RepositionTo(_current);
        var token = _tokenizer.ScanJsxIdentifier();
        _current = _tokenizer.Next();
        return new JsxIdentifier(token.Value ?? string.Empty) { Start = token.Start, End = token.End };
    }

    private List<Node> ParseJsxAttributes()
    {
        var attributes = new List<Node>();
        while (!IsJsxTagEnd() && !Check(TokenKind.Slash) && !Check(TokenKind.EndOfFile))
        {
            var before = _current.Start;

            if (Check(TokenKind.OpenBrace))
            {
                var s = _current.Start;
                Advance();
                Expect(TokenKind.DotDotDot, "'...'");
                var expr = ParseAssignment();
                var end = _current.End;
                Expect(TokenKind.CloseBrace, "'}'");
                attributes.Add(new JsxSpreadAttribute(expr) { Start = s, End = end });
                continue;
            }

            var name = ParseJsxName();
            Node? value = null;
            if (Check(TokenKind.Equals))
            {
                _current = _tokenizer.ScanJsxAttributeValue(); // follows the '='
                if (Check(TokenKind.StringLiteral))
                {
                    value = MakeStringLiteralAndAdvance();
                }
                else if (Check(TokenKind.OpenBrace))
                {
                    Advance();
                    var expr = ParseAssignment();
                    Expect(TokenKind.CloseBrace, "'}'");
                    value = new JsxExpressionContainer(expr) { Start = name.Start, End = expr.End };
                }
                else if (Check(TokenKind.LessThan))
                {
                    value = ParseJsxElementOrFragment();
                }
            }
            attributes.Add(new JsxAttribute(name, value) { Start = name.Start, End = value?.End ?? name.End });

            if (_current.Start == before)
            {
                Advance(); // guarantee progress on malformed input
            }
        }
        return attributes;
    }

    /// <summary>Parses the children of an element, starting behind the current token
    /// (the end of a tag). Stops at the <c>&lt;</c> of the closing tag.</summary>
    private List<Node> ParseJsxChildren()
    {
        var children = new List<Node>();
        while (!Check(TokenKind.EndOfFile))
        {
            // Scan the run of text up to the next '<' or '{'.
            _tokenizer.RepositionAfter(_current);
            var text = _tokenizer.ScanJsxText();
            if (!string.IsNullOrEmpty(text.Value))
            {
                children.Add(new JsxText(text.Value ?? string.Empty) { Start = text.Start, End = text.End });
            }
            _current = _tokenizer.Next();

            if (Check(TokenKind.EndOfFile))
            {
                break;
            }

            if (Check(TokenKind.LessThan))
            {
                if (Peek().Kind == TokenKind.Slash)
                {
                    break; // closing tag — leave '<' as current
                }
                children.Add(ParseJsxTree());
            }
            else if (Check(TokenKind.OpenBrace))
            {
                var s = _current.Start;
                Advance();
                if (Check(TokenKind.CloseBrace))
                {
                    children.Add(new JsxExpressionContainer(null) { Start = s, End = _current.End });
                }
                else
                {
                    // Spread child `{...items}` or a plain expression container.
                    var isSpread = Match(TokenKind.DotDotDot);
                    var expr = ParseNested();
                    if (isSpread)
                    {
                        expr = new SpreadElement(expr) { Start = s, End = expr.End };
                    }
                    children.Add(new JsxExpressionContainer(expr) { Start = s, End = _current.End });

                    if (!Check(TokenKind.CloseBrace))
                    {
                        Error("Expected '}'.");
                        SkipToBrace();
                    }
                }
            }
            else
            {
                break;
            }
        }
        return children;
    }

    // Recovers from an error within `{ … }`, as text can only go on behind it.
    private void SkipToBrace()
    {
        while (!Check(TokenKind.CloseBrace) && !Check(TokenKind.EndOfFile))
        {
            if (Check(TokenKind.OpenBrace))
            {
                SkipBalanced();
            }
            else
            {
                SkipToken();
            }
        }
    }

    private JsxClosingElement ParseJsxClosingElement()
    {
        var start = _current.Start;
        Expect(TokenKind.LessThan, "'<'");
        Expect(TokenKind.Slash, "'/'");
        var name = ParseJsxName();
        return new JsxClosingElement(name) { Start = start, End = CloseJsxTag() };
    }
}
