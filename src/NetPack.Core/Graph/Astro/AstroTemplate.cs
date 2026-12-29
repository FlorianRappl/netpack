namespace NetPack.Graph.Astro;

using System;
using System.Collections.Generic;
using NetPack.Syntax;

/// <summary>Something in an <c>.astro</c> file that cannot be compiled.</summary>
internal sealed class AstroException(string message, int offset) : Exception(message)
{
    /// <summary>The position within the file.</summary>
    public int Offset => offset;
}

/// <summary>A part of the template of an <c>.astro</c> file.</summary>
internal abstract class AstroNode
{
    public int Start { get; init; }
}

/// <summary>Markup that is written as it is, i.e. text, a comment, or the doctype.</summary>
internal sealed class AstroText(string value, bool isComment = false) : AstroNode
{
    public string Value => value;

    public bool IsComment => isComment;

    /// <summary>Whether a reader of the page sees anything of it.</summary>
    public bool IsBlank => isComment || string.IsNullOrWhiteSpace(value);
}

/// <summary>
/// An expression, which consists of JavaScript and of markup in between, as in
/// <c>{items.map((item) => &lt;li>{item}&lt;/li>)}</c>.
/// </summary>
internal sealed class AstroExpression(IReadOnlyList<AstroCode> parts) : AstroNode
{
    public IReadOnlyList<AstroCode> Parts => parts;
}

/// <summary>Either JavaScript or, if there is no text, markup within it.</summary>
internal readonly record struct AstroCode(string? Text, IReadOnlyList<AstroNode> Markup)
{
    public AstroCode(string text)
        : this(text, [])
    {
    }
}

internal enum AstroAttributeKind
{
    /// <summary><c>name</c></summary>
    Empty,

    /// <summary><c>name="text"</c></summary>
    Text,

    /// <summary><c>name={expression}</c>, <c>{name}</c>, or <c>name=`text`</c></summary>
    Expression,

    /// <summary><c>{...expression}</c></summary>
    Spread,
}

/// <summary>An attribute of an element. The text is the one of the file, i.e. still
/// contains character references.</summary>
internal sealed record AstroAttribute(AstroAttributeKind Kind, string Name, string Text, IReadOnlyList<AstroCode> Value, int Start);

internal sealed class AstroElement(string name, List<AstroAttribute> attributes) : AstroNode
{
    public string Name => name;

    public List<AstroAttribute> Attributes => attributes;

    public List<AstroNode> Children { get; } = [];

    /// <summary>Whether the end tag is written. HTML does not ask for it everywhere, e.g. in
    /// case of <c>&lt;p></c> and <c>&lt;li></c>.</summary>
    public bool HasEndTag { get; set; } = true;

    public bool IsFragment => name is "" or "Fragment";

    /// <summary>As in JSX, it depends on the name whether it is a variable.</summary>
    public bool IsComponent => !IsFragment && (char.IsUpper(name[0]) || name.Contains('.'));

    public AstroAttribute? Find(string attribute) => attributes.Find(m => m.Name == attribute);
}

/// <summary>
/// Parses the template of an <c>.astro</c> file. It looks like JSX, but is a superset of
/// HTML: there are void elements (<c>&lt;br></c>), comments, a doctype, optional end tags, and
/// attributes such as <c>@click</c>. Contrary to a parser for HTML the names are case-sensitive,
/// and nothing is moved or added.
///
/// The JavaScript in between is not parsed, but only read as far as it takes to know where
/// it ends and where it contains markup. The generated module goes through the actual parser.
/// </summary>
internal sealed class AstroParser
{
    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "command", "embed", "hr", "img", "input", "keygen", "link", "meta", "param", "source", "track", "wbr",
    };

    // What may be in front of an operand, although it looks like one itself.
    private static readonly HashSet<string> Keywords =
    [
        "return", "typeof", "case", "do", "else", "in", "of", "instanceof", "new", "void", "delete", "throw", "yield", "await", "default", "extends",
    ];

    private readonly string _source;

    // The elements that are open, up to the expression that is being read.
    private List<AstroElement> _open = [];
    private int _i;

    private AstroParser(string source, int start)
    {
        _source = source;
        _i = start;
    }

    public static bool IsVoid(string name) => VoidElements.Contains(name);

    /// <summary>Parses the template, which starts at the given position of the file.</summary>
    public static List<AstroNode> Parse(string source, int start)
    {
        var parser = new AstroParser(source, start);
        var nodes = new List<AstroNode>();
        parser.ReadNodes(nodes);
        return nodes;
    }

    /// <summary>Finds the end of the arguments of a call. The position is the one after the
    /// opening parenthesis.</summary>
    public static int FindEnd(string source, int start)
    {
        var parser = new AstroParser(source, start);
        parser.ReadCode(')', isPlain: true);
        return parser._i;
    }

    private char Current => _i < _source.Length ? _source[_i] : '\0';

    private char Peek(int offset = 1) => _i + offset < _source.Length ? _source[_i + offset] : '\0';

    private bool IsAt(string text) => string.CompareOrdinal(_source, _i, text, 0, text.Length) == 0;

    private static bool IsNameStart(char c) => char.IsAsciiLetter(c) || c is '_' or '$' || c >= 0x80;

    private static bool IsTagPart(char c) => !char.IsWhiteSpace(c) && c is not ('>' or '/' or '{' or '"' or '\'' or '=' or '<' or '\0');

    private static bool IsWordPart(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    /// <summary>Reads until the end tag of the current element, which is not consumed.</summary>
    private void ReadNodes(List<AstroNode> nodes)
    {
        while (_i < _source.Length)
        {
            var start = _i;

            if (Current == '{')
            {
                _i++;
                var parts = ReadCode('}');

                if (parts.Count > 0)
                {
                    nodes.Add(new AstroExpression(parts) { Start = start });
                }
            }
            else if (IsAt("<!--"))
            {
                nodes.Add(ReadComment());
            }
            else if (IsAt("<!"))
            {
                var end = _source.IndexOf('>', _i);
                _i = end < 0 ? _source.Length : end + 1;
                nodes.Add(new AstroText(_source[start.._i]) { Start = start });
            }
            else if (IsAt("</"))
            {
                var name = PeekEndTag(out var end);

                if (_open.Exists(m => m.Name == name))
                {
                    return;
                }

                // A browser does not care about one without a start tag either.
                _i = end;
            }
            else if (IsMarkup())
            {
                nodes.Add(ReadElement());
            }
            else
            {
                do
                {
                    _i++;
                }
                while (_i < _source.Length && Current != '{' && !(Current == '<' && (Peek() is '/' or '!' || IsMarkup())));

                nodes.Add(new AstroText(_source[start.._i]) { Start = start });
            }
        }
    }

    private bool IsMarkup() => Current == '<' && (Peek() == '>' || IsNameStart(Peek()));

    private AstroText ReadComment()
    {
        var start = _i;
        var end = _source.IndexOf("-->", _i + 4, StringComparison.Ordinal);
        _i = end < 0 ? _source.Length : end + 3;
        return new AstroText(_source[start.._i], isComment: true) { Start = start };
    }

    private string PeekEndTag(out int end)
    {
        var start = _i + 2;
        end = start;

        while (end < _source.Length && IsTagPart(_source[end]))
        {
            end++;
        }

        var name = _source[start..end];
        end = _source.IndexOf('>', end);
        end = end < 0 ? _source.Length : end + 1;
        return name;
    }

    private AstroElement ReadElement()
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(static m => m.ReadElement(), this);
        }

        var start = _i++;
        var nameStart = _i;

        while (_i < _source.Length && IsTagPart(Current))
        {
            _i++;
        }

        var name = _source[nameStart.._i];

        // The type arguments of a component, as in `<List<Item> items={items}>`.
        if (Current == '<' && name.Length > 0 && char.IsUpper(name[0]))
        {
            SkipTypeArguments();
        }

        var element = new AstroElement(name, []) { Start = start };
        var isClosed = ReadAttributes(element);

        if (isClosed || IsVoid(name))
        {
            element.HasEndTag = !IsVoid(name);
            return element;
        }

        if (name is "script" or "style" || element.Find("is:raw") is not null)
        {
            ReadRaw(element);
            return element;
        }

        _open.Add(element);
        ReadNodes(element.Children);
        _open.RemoveAt(_open.Count - 1);

        if (_i < _source.Length && PeekEndTag(out var end) == name)
        {
            _i = end;
        }
        else if (element.IsComponent || element.IsFragment)
        {
            throw new AstroException($"The end tag </{name}> is missing.", start);
        }
        else
        {
            element.HasEndTag = false;
        }

        return element;
    }

    private void SkipTypeArguments()
    {
        var depth = 0;

        while (_i < _source.Length)
        {
            var c = _source[_i++];

            if (c is '"' or '\'')
            {
                _i--;
                SkipString();
            }
            else if (c == '<')
            {
                depth++;
            }
            else if (c == '>' && _source[_i - 2] != '=' && --depth == 0)
            {
                return;
            }
        }
    }

    private void ReadRaw(AstroElement element)
    {
        var start = _i;
        var end = start;

        do
        {
            end = _source.IndexOf($"</{element.Name}", end, StringComparison.OrdinalIgnoreCase);

            if (end < 0)
            {
                throw new AstroException($"The end tag </{element.Name}> is missing.", element.Start);
            }

            _i = end;
            end++;
        }
        while (!PeekEndTag(out _).Equals(element.Name, StringComparison.OrdinalIgnoreCase));

        if (_i > start)
        {
            element.Children.Add(new AstroText(_source[start.._i]) { Start = start });
        }

        PeekEndTag(out _i);
    }

    /// <summary>Reads the rest of a start tag. Returns true if it is an end tag, too.</summary>
    private bool ReadAttributes(AstroElement element)
    {
        while (_i < _source.Length)
        {
            var start = _i;

            if (char.IsWhiteSpace(Current))
            {
                _i++;
            }
            else if (Current == '>')
            {
                _i++;
                return false;
            }
            else if (IsAt("/>"))
            {
                _i += 2;
                return true;
            }
            else if (IsAt("/*") || IsAt("//"))
            {
                SkipComment();
            }
            else if (Current == '/')
            {
                _i++;
            }
            else if (Current == '{')
            {
                _i++;
                ReadBraces(element, start);
            }
            else
            {
                element.Attributes.Add(ReadAttribute());
            }
        }

        throw new AstroException($"The tag <{element.Name}> is not complete.", element.Start);
    }

    private void ReadBraces(AstroElement element, int start)
    {
        var parts = ReadCode('}');

        if (parts.Count == 0)
        {
            return;
        }

        var text = parts[0].Text?.TrimStart() ?? "";

        if (text.StartsWith("...", StringComparison.Ordinal))
        {
            element.Attributes.Add(new AstroAttribute(AstroAttributeKind.Spread, "", "", [new AstroCode(text[3..]), .. parts.GetRange(1, parts.Count - 1)], start));
        }
        else
        {
            text = text.TrimEnd();

            if (parts.Count > 1 || !CharUtil.IsIdentifierName(text))
            {
                throw new AstroException("An attribute without a name has to be a variable or start with `...`.", start);
            }

            element.Attributes.Add(new AstroAttribute(AstroAttributeKind.Expression, text, "", [new AstroCode(text)], start));
        }
    }

    private AstroAttribute ReadAttribute()
    {
        var start = _i;

        do
        {
            _i++;
        }
        while (_i < _source.Length && !char.IsWhiteSpace(Current) && Current is not ('=' or '>' or '{') && !IsAt("/>"));

        var name = _source[start.._i];
        var end = _i;

        while (char.IsWhiteSpace(Current))
        {
            _i++;
        }

        if (Current != '=')
        {
            _i = end;
            return new AstroAttribute(AstroAttributeKind.Empty, name, "", [], start);
        }

        _i++;

        while (char.IsWhiteSpace(Current))
        {
            _i++;
        }

        var valueStart = _i;

        switch (Current)
        {
            case '{':
                _i++;
                var value = ReadCode('}');
                return new AstroAttribute(AstroAttributeKind.Expression, name, "", value.Count > 0 ? value : [new AstroCode("undefined")], start);

            case '`':
                var parts = new CodeBuilder();
                ReadTemplateLiteral(parts, isPlain: false);
                return new AstroAttribute(AstroAttributeKind.Expression, name, "", parts.ToList(), start);

            case '"' or '\'':
                var close = _source.IndexOf(Current, _i + 1);

                if (close < 0)
                {
                    throw new AstroException($"The value of the attribute '{name}' is not complete.", start);
                }

                _i = close + 1;
                return new AstroAttribute(AstroAttributeKind.Text, name, _source[(valueStart + 1)..close], [], start);

            default:
                while (_i < _source.Length && !char.IsWhiteSpace(Current) && Current != '>' && !IsAt("/>"))
                {
                    _i++;
                }

                return new AstroAttribute(AstroAttributeKind.Text, name, _source[valueStart.._i], [], start);
        }
    }

    // -- JavaScript ----------------------------------------------------------------

    /// <summary>Collects the parts of an expression.</summary>
    private sealed class CodeBuilder
    {
        private readonly List<AstroCode> _parts = [];
        private readonly System.Text.StringBuilder _text = new();

        public void Add(ReadOnlySpan<char> text) => _text.Append(text);

        public void Add(IReadOnlyList<AstroNode> markup)
        {
            Flush();
            _parts.Add(new AstroCode(null, markup));
        }

        /// <summary>Provides the parts, or none if there is nothing but white space.</summary>
        public List<AstroCode> ToList()
        {
            Flush();
            return _parts.Exists(m => m.Text is null || !string.IsNullOrWhiteSpace(m.Text)) ? _parts : [];
        }

        private void Flush()
        {
            if (_text.Length > 0)
            {
                _parts.Add(new AstroCode(_text.ToString()));
                _text.Clear();
            }
        }
    }

    private List<AstroCode> ReadCode(char close, bool isPlain = false)
    {
        var parts = new CodeBuilder();
        ReadCode(parts, close, isPlain);
        return parts.ToList();
    }

    /// <summary>
    /// Reads JavaScript up to the given bracket, which is consumed. Comments are left out, as
    /// one of them could be all that there is.
    /// </summary>
    private void ReadCode(CodeBuilder parts, char close, bool isPlain)
    {
        if (StackGuard.IsLow)
        {
            StackGuard.Continue(static m => m.Item1.ReadCode(m.parts, m.close, m.isPlain), (this, parts, close, isPlain));
            return;
        }

        var begin = _i - 1;
        var depth = 0;
        // Tells an operator from the start of a regular expression, or of markup.
        var expectsOperand = true;

        while (_i < _source.Length)
        {
            var start = _i;
            var c = Current;

            if (char.IsWhiteSpace(c))
            {
                parts.Add([c]);
                _i++;
            }
            else if (IsAt("//") || IsAt("/*"))
            {
                SkipComment();
                parts.Add(" ");
            }
            else if (c is '"' or '\'')
            {
                SkipString();
                parts.Add(_source.AsSpan(start, _i - start));
                expectsOperand = false;
            }
            else if (c == '`')
            {
                ReadTemplateLiteral(parts, isPlain);
                expectsOperand = false;
            }
            else if (c == '/' && expectsOperand)
            {
                SkipRegex();
                parts.Add(_source.AsSpan(start, _i - start));
                expectsOperand = false;
            }
            else if (!isPlain && expectsOperand && (IsMarkup() || IsAt("<!--")) && !IsTypeParameter())
            {
                parts.Add(ReadMarkup());
                expectsOperand = false;
            }
            else if (IsWordPart(c))
            {
                while (_i < _source.Length && IsWordPart(Current))
                {
                    _i++;
                }

                var word = _source.AsSpan(start, _i - start);
                parts.Add(word);
                expectsOperand = Keywords.Contains(word.ToString()) && !(start > 0 && _source[start - 1] == '.');
            }
            else
            {
                if (c is '(' or '[' or '{')
                {
                    depth++;
                }
                else if (c is ')' or ']' or '}')
                {
                    if (depth == 0)
                    {
                        if (c != close)
                        {
                            throw new AstroException($"Expected '{close}', but found '{c}'.", start);
                        }

                        _i++;
                        return;
                    }

                    depth--;
                }

                parts.Add([c]);
                _i++;
                expectsOperand = c is not (')' or ']' or '}');
            }
        }

        throw new AstroException($"The closing '{close}' is missing.", begin);
    }

    /// <summary>
    /// Reads the markup at the current position of an expression. There may be several
    /// elements in a row, even though JSX asks for a fragment then.
    /// </summary>
    private List<AstroNode> ReadMarkup()
    {
        var open = _open;
        var nodes = new List<AstroNode>();
        _open = [];

        while (true)
        {
            nodes.Add(IsAt("<!--") ? ReadComment() : ReadElement());
            var end = _i;

            while (char.IsWhiteSpace(Current))
            {
                _i++;
            }

            if (!IsMarkup() && !IsAt("<!--"))
            {
                _i = end;
                _open = open;
                return nodes;
            }

            if (_i > end)
            {
                nodes.Add(new AstroText(_source[end.._i]) { Start = end });
            }
        }
    }

    // `<T,>(a: T) => a` and `<T extends A>(a: T) => a` are functions.
    private bool IsTypeParameter()
    {
        var i = _i + 1;

        while (i < _source.Length && IsWordPart(_source[i]))
        {
            i++;
        }

        if (i == _i + 1)
        {
            return false;
        }

        while (i < _source.Length && char.IsWhiteSpace(_source[i]))
        {
            i++;
        }

        return i < _source.Length && (_source[i] == ',' || string.CompareOrdinal(_source, i, "extends ", 0, 8) == 0);
    }

    private void ReadTemplateLiteral(CodeBuilder parts, bool isPlain)
    {
        var begin = _i;
        var start = _i++;

        while (_i < _source.Length)
        {
            if (Current == '\\')
            {
                _i += 2;
            }
            else if (IsAt("${"))
            {
                _i += 2;
                parts.Add(_source.AsSpan(start, _i - start));
                ReadCode(parts, '}', isPlain);
                start = _i - 1;
            }
            else if (_source[_i++] == '`')
            {
                parts.Add(_source.AsSpan(start, _i - start));
                return;
            }
        }

        throw new AstroException("The template literal is not complete.", begin);
    }

    private void SkipString()
    {
        var start = _i;
        var quote = _source[_i++];

        while (_i < _source.Length && Current != quote && Current != '\n')
        {
            _i += Current == '\\' ? 2 : 1;
        }

        if (Current != quote)
        {
            throw new AstroException("The string is not complete.", start);
        }

        _i++;
    }

    private void SkipRegex()
    {
        var isClass = false;
        _i++;

        while (_i < _source.Length && Current != '\n' && (isClass || Current != '/'))
        {
            isClass = Current switch { '[' => true, ']' => false, _ => isClass };
            _i += Current == '\\' ? 2 : 1;
        }

        _i = Math.Min(_i + 1, _source.Length);
    }

    private void SkipComment()
    {
        var isLine = Peek() == '/';
        var end = _source.IndexOf(isLine ? "\n" : "*/", _i + 2, StringComparison.Ordinal);
        _i = end < 0 ? _source.Length : isLine ? end : end + 2;
    }
}
