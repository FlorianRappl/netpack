namespace NetPack.Graph;

using System.Collections.Generic;
using System.Linq;
using NetPack.Syntax;
using NetPack.Syntax.Ast;

/// <summary>Something in a single-file component that cannot be compiled. The position is an
/// offset within the block that has it.</summary>
internal sealed class VueSfcException(string message, string source, int offset) : System.Exception(message)
{
    public string Script { get; } = source;

    public int Offset { get; } = offset;
}

/// <summary>A property of <c>defineProps&lt;T&gt;()</c>: the constructors that Vue uses to check
/// (and cast) a value. There are none if anything is allowed.</summary>
internal sealed record VueProp(IReadOnlyList<string> Types, bool IsOptional, bool SkipCheck = false)
{
    /// <summary>The runtime declaration, e.g. <c>{ type: String, required: true }</c>.</summary>
    public string Declaration => $"{{ {TypeDeclaration}, required: {(IsOptional ? "false" : "true")} }}";

    public string TypeDeclaration => $"type: {Types.Count switch { 0 => "null", 1 => Types[0], _ => $"[{string.Join(", ", Types)}]" }}{(SkipCheck ? ", skipCheck: true" : "")}";
}

/// <summary>
/// Answers what the macros of <c>&lt;script setup lang="ts"&gt;</c> have to know about types.
/// These are erased by the parser, so the few that matter are read from the source here: the
/// members of what is passed to <c>defineProps</c> and <c>defineEmits</c>, and which
/// constructor stands for the type of a property.
///
/// Only the component itself is looked at, i.e. its two scripts. Where the members have to be
/// known, but are declared elsewhere, there is an error. The mere type of a property does not
/// need to be known. It is not checked at runtime then.
/// </summary>
internal sealed class VueTypes
{
    private readonly Dictionary<string, List<Declared>> _declarations = [];
    private readonly Dictionary<string, string> _imports = [];

    private sealed record Declared(string Source, int Start);

    /// <summary>Makes the types of a script known.</summary>
    public void Add(string source, SourceFile module)
    {
        foreach (var statement in module.Body)
        {
            switch (statement is ExportNamedDeclaration { Declaration: { } inner } ? inner : statement)
            {
                case TypeOnlyDeclaration { Name: { } name } type:
                    if (!_declarations.TryGetValue(name, out var list))
                    {
                        _declarations[name] = list = [];
                    }

                    list.Add(new(source, type.Start));
                    break;
                case ImportDeclaration import:
                    foreach (var specifier in import.Specifiers)
                    {
                        _imports[specifier.Local.Name] = import.Source.Value;
                    }
                    break;
            }
        }
    }

    /// <summary>Gets the type arguments of a call, which are in front of its parentheses.</summary>
    public static IReadOnlyList<VueType> GetArguments(string source, CallExpression call)
        => new VueTypeReader(source, call.Callee.End).ReadArguments();

    // -- props -------------------------------------------------------------

    public IReadOnlyDictionary<string, VueProp> GetProps(VueType type)
    {
        var props = new Dictionary<string, VueProp>();

        foreach (var (name, member) in GetMembers(type, []).Properties)
        {
            props.Add(name, GetProp(member.Types, member.IsOptional));
        }

        return props;
    }

    public VueProp GetProp(IReadOnlyList<VueType> types, bool isOptional)
    {
        var names = types.SelectMany(m => Infer(m, [])).Distinct().ToList();

        if (!names.Remove(Unknown))
        {
            return new(names, isOptional);
        }

        // These two have an influence on the value, i.e. are more than a check.
        var relevant = names.Where(m => m is "Boolean" or "Function").ToList();
        return new(relevant, isOptional, relevant.Count > 0);
    }

    // -- emits -------------------------------------------------------------

    /// <summary>Gets the names of the events, which are either the members of the type or the
    /// first parameter of its call signatures.</summary>
    public IReadOnlyList<string> GetEvents(VueType type)
    {
        var members = GetMembers(type, []);
        var names = new List<string>(members.Properties.Keys);

        foreach (var parameter in members.Calls)
        {
            names.AddRange(GetStrings(parameter ?? throw Fail(type, "An event needs a name"), []));
        }

        return [.. names.Distinct()];
    }

    // A list, as otherwise the work is done later on, where nobody checks the stack.
    private List<string> GetStrings(VueType type, HashSet<string> seen) => StackGuard.IsLow ? StackGuard.Continue(static m => m.self.GetStrings(m.type, m.seen), (self: this, type, seen)) : type switch
    {
        VueLiteral { TypeName: "String", Value: { } value } => [value],
        VueUnion { IsIntersection: false } union => [.. union.Types.SelectMany(m => GetStrings(m, seen))],
        VueReference { Name: var name } when Find(name) is [var alias] && seen.Add(name) => GetStrings(alias, seen),
        _ => throw Fail(type, $"The names of the events have to be literals, which {Describe(type)}"),
    };

    // -- members -----------------------------------------------------------

    private sealed record Member(IReadOnlyList<VueType> Types, bool IsOptional);

    private sealed class Members
    {
        public Dictionary<string, Member> Properties { get; } = [];

        /// <summary>The first parameter of each call signature.</summary>
        public List<VueType?> Calls { get; } = [];

        /// <summary>Everything the others have, too. A member of several is one of them all.</summary>
        public static Members Combine(IReadOnlyList<Members> all, bool isUnion)
        {
            var result = new Members();

            foreach (var name in all.SelectMany(m => m.Properties.Keys).Distinct())
            {
                var found = all.Where(m => m.Properties.ContainsKey(name)).Select(m => m.Properties[name]).ToList();
                var isOptional = isUnion ? found.Count < all.Count || found.Any(m => m.IsOptional) : found.All(m => m.IsOptional);
                result.Properties.Add(name, new([.. found.SelectMany(m => m.Types)], isOptional));
            }

            result.Calls.AddRange(all.SelectMany(m => m.Calls));
            return result;
        }
    }

    private Members GetMembers(VueType type, HashSet<string> seen)
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(static m => m.self.GetMembers(m.type, m.seen), (self: this, type, seen));
        }

        switch (type)
        {
            case VueObject obj:
                var own = new Members();

                foreach (var member in obj.Members)
                {
                    // A method may be there several times, as it can have overloads.
                    own.Properties[member.Name] = new([member.Type], member.IsOptional);
                }

                own.Calls.AddRange(obj.Calls);

                foreach (var parent in obj.Extends)
                {
                    var inherited = GetMembers(parent, [.. seen]);
                    own.Calls.AddRange(inherited.Calls);

                    foreach (var (name, member) in inherited.Properties)
                    {
                        own.Properties.TryAdd(name, member);
                    }
                }

                return own;

            case VueFunction function:
                var result = new Members();
                result.Calls.Add(function.Parameter);
                return result;

            case VueUnion union:
                return Members.Combine([.. union.Types.Select(m => GetMembers(m, [.. seen]))], !union.IsIntersection);

            case VueReference { Arguments: [var target, ..] } reference when Find(reference.Name) is [] && !_imports.ContainsKey(reference.Name):
                return GetUtility(reference, target, seen) ?? throw FailUnresolved(type);

            case VueReference reference when Find(reference.Name) is { Count: > 0 } found && seen.Add(reference.Name):
                return Members.Combine([.. found.Select(m => GetMembers(m, seen))], false);

            default:
                throw FailUnresolved(type);
        }
    }

    private Members? GetUtility(VueReference reference, VueType target, HashSet<string> seen)
    {
        Members Select(System.Func<string, bool> condition, bool? isOptional = null)
        {
            var result = new Members();

            foreach (var (name, member) in GetMembers(target, seen).Properties.Where(m => condition(m.Key)))
            {
                result.Properties.Add(name, member with { IsOptional = isOptional ?? member.IsOptional });
            }

            return result;
        }

        switch (reference.Name)
        {
            case "Partial":
                return Select(_ => true, true);
            case "Required":
                return Select(_ => true, false);
            case "Readonly":
                return GetMembers(target, seen);
            case "Pick" or "Omit" when reference.Arguments is [_, var keys]:
                var names = GetStrings(keys, []).ToHashSet();
                return Select(m => names.Contains(m) == (reference.Name == "Pick"));
            default:
                return null;
        }
    }

    // -- runtime types -----------------------------------------------------

    private const string Unknown = "";

    // A list, as otherwise the work is done later on, where nobody checks the stack.
    private List<string> Infer(VueType type, HashSet<string> seen)
        => StackGuard.IsLow ? StackGuard.Continue(static m => m.self.Infer(m.type, m.seen), (self: this, type, seen)) : [.. InferCore(type, seen)];

    private IEnumerable<string> InferCore(VueType type, HashSet<string> seen)
    {
        switch (type)
        {
            case VueLiteral literal:
                return [literal.TypeName];
            case VueFunction:
                return ["Function"];
            case VueObject obj:
                return obj.Calls.Count == 0 ? ["Object"] : obj.Members.Count == 0 ? ["Function"] : ["Function", "Object"];
            case VueArray:
                return ["Array"];
            case VueUnion { IsIntersection: true } intersection:
                // `string & {}` is still a string.
                var all = intersection.Types.SelectMany(m => Infer(m, [.. seen])).Where(m => m != Unknown).ToList();
                return all.Count == 0 ? [Unknown] : all.Any(m => m is not "Object") ? all.Where(m => m is not "Object") : all;
            case VueUnion union:
                return union.Types.SelectMany(m => Infer(m, [.. seen]));
            case VueReference reference when Find(reference.Name) is { Count: > 0 } found:
                return seen.Add(reference.Name) ? found.SelectMany(m => Infer(m, seen)) : [Unknown];
            case VueReference reference when !_imports.ContainsKey(reference.Name):
                return InferGlobal(reference, seen);
            default:
                return [Unknown];
        }
    }

    private IEnumerable<string> InferGlobal(VueReference reference, HashSet<string> seen)
    {
        switch (reference.Name)
        {
            case "string":
                return ["String"];
            case "number":
                return ["Number"];
            case "boolean":
                return ["Boolean"];
            case "bigint":
                return ["BigInt"];
            case "symbol":
                return ["Symbol"];
            case "object":
                return ["Object"];
            case "null":
                return ["null"];
            case "Array" or "Function" or "Object" or "Set" or "Map" or "WeakSet" or "WeakMap" or "Date" or "Promise" or "Error" or "RegExp":
                return [reference.Name];
            case "Partial" or "Required" or "Readonly" or "Record" or "Pick" or "Omit" or "InstanceType":
                return ["Object"];
            case "Uppercase" or "Lowercase" or "Capitalize" or "Uncapitalize":
                return ["String"];
            case "ReadonlyArray" or "Parameters" or "ConstructorParameters":
                return ["Array"];
            case "ReadonlyMap":
                return ["Map"];
            case "ReadonlySet":
                return ["Set"];
            case "NonNullable" when reference.Arguments is [var inner]:
                return Infer(inner, seen).Where(m => m != "null");
            case "Extract" when reference.Arguments is [_, var selected]:
                return Infer(selected, seen);
            case "Exclude" or "OmitThisParameter" when reference.Arguments is [var original, ..]:
                return Infer(original, seen);
            default:
                // Anything that is not declared here. This includes the DOM, e.g. HTMLElement,
                // which does not exist while a page is rendered on the server.
                return [Unknown];
        }
    }

    // -- declarations ------------------------------------------------------

    /// <summary>Gets what a name stands for. An interface can have several declarations.</summary>
    private List<VueType> Find(string name)
        => _declarations.TryGetValue(name, out var found) ? [.. found.Select(m => new VueTypeReader(m.Source, m.Start).ReadDeclaration())] : [];

    private VueSfcException FailUnresolved(VueType type)
        => Fail(type, $"The members of the type have to be known, which {Describe(type)}");

    private static VueSfcException Fail(VueType type, string message)
        => new($"{message}.", type.Source, type.Start);

    private string Describe(VueType type) => type switch
    {
        VueReference { Name: var name } when _imports.TryGetValue(name.Split('.')[0], out var from)
            => $"is not possible for '{name}' as it is imported from \"{from}\". Declare it in the component, or pass the declaration for the runtime instead",
        VueReference { Name: var name } => $"is not possible for '{name}'",
        _ => "is not possible for this kind of type",
    };
}

// -- the types that are told apart ---------------------------------------------

/// <summary>A type that has no further meaning here, unless it is one of the others.</summary>
internal record VueType(string Source, int Start);

/// <summary>A name, including those of the language such as <c>string</c>.</summary>
internal sealed record VueReference(string Source, int Start, string Name, IReadOnlyList<VueType> Arguments) : VueType(Source, Start);

internal sealed record VueLiteral(string Source, int Start, string TypeName, string? Value) : VueType(Source, Start);

/// <summary>An object with the first parameters of its call signatures.</summary>
internal sealed record VueObject(string Source, int Start, IReadOnlyList<VueTypeMember> Members, IReadOnlyList<VueType?> Calls, IReadOnlyList<VueType> Extends) : VueType(Source, Start);

internal sealed record VueFunction(string Source, int Start, VueType? Parameter) : VueType(Source, Start);

internal sealed record VueArray(string Source, int Start) : VueType(Source, Start);

/// <summary>Either <c>A | B</c> or <c>A &amp; B</c>.</summary>
internal sealed record VueUnion(string Source, int Start, IReadOnlyList<VueType> Types, bool IsIntersection) : VueType(Source, Start);

internal sealed record VueTypeMember(string Name, VueType Type, bool IsOptional);

/// <summary>
/// Reads types from a source that has been parsed already, i.e. is known to be correct. What
/// is not modelled is skipped and becomes a plain <see cref="VueType"/>.
/// </summary>
internal sealed class VueTypeReader
{
    private readonly string _source;
    private readonly Tokenizer _tokenizer;
    private Token _current;

    public VueTypeReader(string source, int start)
    {
        _source = source;
        _tokenizer = new Tokenizer(source);
        _tokenizer.Reset(new TokenizerState(start, 1, 0, TokenKind.Semicolon, 0));
        _current = _tokenizer.Next();
    }

    /// <summary>Reads <c>&lt;A, B&gt;</c>, if there is any.</summary>
    public IReadOnlyList<VueType> ReadArguments()
    {
        var types = new List<VueType>();

        if (Match(TokenKind.LessThan))
        {
            do
            {
                types.Add(ReadType());
            }
            while (Match(TokenKind.Comma));

            CloseAngle();
        }

        return types;
    }

    /// <summary>Reads an interface or the type of an alias.</summary>
    public VueType ReadDeclaration()
    {
        while (_current.Kind is not (TokenKind.InterfaceKeyword or TokenKind.TypeKeyword or TokenKind.EndOfFile))
        {
            Advance(); // `export` or `declare`
        }

        var start = _current.Start;
        var isInterface = _current.Kind == TokenKind.InterfaceKeyword;
        Advance();
        Advance(); // the name
        SkipTypeParameters();

        if (!isInterface)
        {
            Match(TokenKind.Equals);
            return ReadType();
        }

        var parents = new List<VueType>();

        if (Check(TokenKind.ExtendsKeyword))
        {
            do
            {
                var end = _current.End;
                Advance();
                // The usual way to tell Vue that it is about attributes instead of props.
                var isIgnored = _source.AsSpan(end, _current.Start - end).Contains("@vue-ignore", System.StringComparison.Ordinal);
                var parent = ReadType();

                if (!isIgnored)
                {
                    parents.Add(parent);
                }
            }
            while (Check(TokenKind.Comma));
        }

        return Check(TokenKind.OpenBrace) ? ReadObject(parents) : new VueType(_source, start);
    }

    private VueType ReadType()
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(ReadType);
        }

        var start = _current.Start;
        var type = ReadUnion(TokenKind.Bar);

        // `A extends B ? C : D`, or `value is string` as the result of a function.
        if (Check(TokenKind.ExtendsKeyword) && !_isConstraint)
        {
            Advance();
            _isConstraint = true;
            ReadType();
            _isConstraint = false;
            Match(TokenKind.Question);
            ReadType();
            Match(TokenKind.Colon);
            ReadType();
            return new VueType(_source, start);
        }

        return type;
    }

    // Set for the operand of `extends`, which is not the start of another conditional type.
    private bool _isConstraint;

    private VueType ReadUnion(TokenKind separator)
    {
        var start = _current.Start;
        var types = new List<VueType>();
        Match(separator);

        do
        {
            types.Add(separator == TokenKind.Bar ? ReadUnion(TokenKind.Ampersand) : ReadPostfix());
        }
        while (Match(separator));

        return types.Count == 1 ? types[0] : new VueUnion(_source, start, types, separator == TokenKind.Ampersand);
    }

    private VueType ReadPostfix()
    {
        var start = _current.Start;
        var type = ReadPrimary();

        while (Check(TokenKind.OpenBracket) && !_current.PrecededByNewLine)
        {
            Advance();

            if (Match(TokenKind.CloseBracket))
            {
                type = new VueArray(_source, start);
            }
            else
            {
                ReadType(); // `A["b"]`
                Match(TokenKind.CloseBracket);
                type = new VueType(_source, start);
            }
        }

        return type;
    }

    private VueType ReadPrimary()
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(ReadPrimary);
        }

        var start = _current.Start;
        var token = _current;
        var text = _tokenizer.GetText(token);

        switch (token.Kind)
        {
            case TokenKind.OpenBrace:
                return ReadObject([]);
            case TokenKind.OpenBracket:
                SkipBalanced();
                return new VueArray(_source, start);
            case TokenKind.OpenParen when !IsFunction():
                Advance();
                var inner = ReadNested();
                Match(TokenKind.CloseParen);
                return inner;
            case TokenKind.OpenParen or TokenKind.LessThan:
                return ReadFunction();
            case TokenKind.NewKeyword:
                Advance();
                ReadFunction();
                return new VueFunction(_source, start, null);
            case TokenKind.StringLiteral:
                Advance();
                return new VueLiteral(_source, start, "String", GetString(token));
            case TokenKind.NoSubstitutionTemplate:
                Advance();
                return new VueLiteral(_source, start, "String", text[1..^1]);
            case TokenKind.TemplateHead:
                SkipTemplate();
                return new VueLiteral(_source, start, "String", null);
            case TokenKind.Minus:
                Advance();
                return ReadPrimary();
            case TokenKind.NumericLiteral:
                Advance();
                return new VueLiteral(_source, start, "Number", null);
            case TokenKind.BigIntLiteral:
                Advance();
                return new VueLiteral(_source, start, "BigInt", null);
            case TokenKind.TrueKeyword or TokenKind.FalseKeyword:
                Advance();
                return new VueLiteral(_source, start, "Boolean", null);
        }

        Advance();

        switch (text)
        {
            case "readonly" when IsOperand():
                return ReadPostfix();
            case "unique" when IsOperand():
                ReadPostfix();
                return new VueLiteral(_source, start, "Symbol", null);
            case "keyof" or "infer" when IsOperand():
                ReadPostfix();
                return new VueType(_source, start);
            case "asserts" when IsOperand():
                Advance();
                return ReadPredicate(start);
            case "abstract" when Check(TokenKind.NewKeyword):
                return ReadPrimary();
            case "typeof":
                if (Check(TokenKind.ImportKeyword))
                {
                    return ReadPrimary();
                }

                ReadName(_tokenizer.GetText(_current), true);
                ReadArguments();
                return new VueType(_source, start);
            case "import":
                SkipBalanced();
                ReadName("import", false);
                ReadArguments();
                return new VueType(_source, start);
        }

        if (_current.Kind == TokenKind.IsKeyword && !_current.PrecededByNewLine)
        {
            return ReadPredicate(start);
        }

        var name = ReadName(text, false);
        return new VueReference(_source, start, name, _current.PrecededByNewLine ? [] : ReadArguments());
    }

    // `value is string`
    private VueType ReadPredicate(int start)
    {
        if (Match(TokenKind.IsKeyword))
        {
            ReadType();
        }

        return new VueLiteral(_source, start, "Boolean", null);
    }

    private string ReadName(string name, bool isAtStart)
    {
        if (isAtStart)
        {
            Advance();
        }

        while (Match(TokenKind.Dot))
        {
            name = $"{name}.{_tokenizer.GetText(_current)}";
            Advance();
        }

        return name;
    }

    private VueType ReadNested()
    {
        var isConstraint = _isConstraint;
        _isConstraint = false;
        var type = ReadType();
        _isConstraint = isConstraint;
        return type;
    }

    private VueFunction ReadFunction()
    {
        var start = _current.Start;
        SkipTypeParameters();
        var parameter = ReadParameters();

        if (Match(TokenKind.Arrow))
        {
            ReadType();
        }

        return new VueFunction(_source, start, parameter);
    }

    /// <summary>Reads <c>(a: A, b: B)</c> and returns the type of the first one.</summary>
    private VueType? ReadParameters()
    {
        var state = _tokenizer.Snapshot();
        var open = _current;
        SkipBalanced();
        var end = (_tokenizer.Snapshot(), _current);
        _tokenizer.Reset(state);
        _current = open;
        Advance();
        VueType? result = null;

        if (_current.Kind is not (TokenKind.CloseParen or TokenKind.OpenBrace or TokenKind.OpenBracket or TokenKind.DotDotDot))
        {
            Advance();
            Match(TokenKind.Question);

            if (Match(TokenKind.Colon))
            {
                result = ReadNested();
            }
        }

        _tokenizer.Reset(end.Item1);
        _current = end._current;
        return result;
    }

    private bool IsFunction()
    {
        var state = _tokenizer.Snapshot();
        var current = _current;
        SkipBalanced();
        var result = Check(TokenKind.Arrow);
        _tokenizer.Reset(state);
        _current = current;
        return result;
    }

    private VueType ReadObject(IReadOnlyList<VueType> parents)
    {
        var start = _current.Start;
        var members = new List<VueTypeMember>();
        var calls = new List<VueType?>();
        var isMapped = false;
        Advance(); // {

        while (_current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
        {
            if (Match(TokenKind.Semicolon) || Match(TokenKind.Comma))
            {
                continue;
            }

            if (_current.Kind is TokenKind.OpenParen or TokenKind.LessThan)
            {
                SkipTypeParameters();
                calls.Add(ReadParameters());
                SkipResult();
                continue;
            }

            if (_current.Kind is TokenKind.Plus or TokenKind.Minus)
            {
                Advance(); // `-readonly [K in T]`
                isMapped = true;
                continue;
            }

            var token = _current;
            var text = _tokenizer.GetText(token);

            if (token.Kind == TokenKind.OpenBracket)
            {
                // Either an index signature, which does not have a name, or a mapped type.
                Advance();
                Advance();
                isMapped |= Check(TokenKind.InKeyword);
                var isIndex = Check(TokenKind.Colon) || isMapped;

                if (!isIndex)
                {
                    throw new VueSfcException("The name of a member must not be computed.", _source, token.Start);
                }

                while (!Check(TokenKind.CloseBracket) && !Check(TokenKind.EndOfFile))
                {
                    SkipOne();
                }

                Advance();
                Match(TokenKind.Minus);
                Match(TokenKind.Plus);
                Match(TokenKind.Question);
                SkipResult();
                continue;
            }

            Advance();

            if (text is "readonly" or "get" or "set" && !IsMemberEnd())
            {
                continue;
            }

            var name = token.Kind == TokenKind.StringLiteral ? GetString(token) : text;
            var isOptional = Match(TokenKind.Question);

            if (_current.Kind is TokenKind.OpenParen or TokenKind.LessThan)
            {
                SkipTypeParameters();
                var method = new VueFunction(_source, token.Start, ReadParameters());
                SkipResult();
                members.Add(new(name, method, isOptional));
            }
            else
            {
                VueType type = Match(TokenKind.Colon) ? ReadNested() : new VueType(_source, token.Start);
                members.Add(new(name, type, isOptional));
            }
        }

        Advance(); // }
        return isMapped ? new VueType(_source, start) : new VueObject(_source, start, members, calls, parents);
    }

    // After a modifier: it is itself the name if nothing else follows.
    private bool IsMemberEnd() => _current.PrecededByNewLine
        || _current.Kind is TokenKind.Colon or TokenKind.Question or TokenKind.OpenParen or TokenKind.LessThan or TokenKind.Semicolon or TokenKind.Comma or TokenKind.CloseBrace;

    private void SkipResult()
    {
        if (Match(TokenKind.Colon))
        {
            ReadNested();
        }
    }

    // `readonly`, `keyof` and so on may also be the name of a type.
    private bool IsOperand() => !_current.PrecededByNewLine
        && (_current.Kind is TokenKind.OpenBrace or TokenKind.OpenBracket or TokenKind.OpenParen or TokenKind.StringLiteral || Keywords.IsIdentifierName(_current.Kind))
        && _current.Kind is not (TokenKind.ExtendsKeyword or TokenKind.IsKeyword);

    private void SkipTypeParameters()
    {
        if (!Match(TokenKind.LessThan))
        {
            return;
        }

        while (_current.Kind is not (TokenKind.GreaterThan or TokenKind.EndOfFile))
        {
            // The name with its modifiers.
            while (_current.Kind is not (TokenKind.ExtendsKeyword or TokenKind.Equals or TokenKind.Comma or TokenKind.GreaterThan or TokenKind.EndOfFile))
            {
                Advance();
            }

            if (Match(TokenKind.ExtendsKeyword))
            {
                ReadNested();
            }

            if (Match(TokenKind.Equals))
            {
                ReadNested();
            }

            if (!Match(TokenKind.Comma))
            {
                break;
            }
        }

        CloseAngle();
    }

    private void CloseAngle()
    {
        if (_current.Kind is TokenKind.GreaterThanEquals or TokenKind.GreaterThanGreaterThan or TokenKind.GreaterThanGreaterThanEquals
            or TokenKind.GreaterThanGreaterThanGreaterThan or TokenKind.GreaterThanGreaterThanGreaterThanEquals)
        {
            _current = _tokenizer.SplitFirstCharacter(_current);
        }
        else
        {
            Match(TokenKind.GreaterThan);
        }
    }

    private void SkipOne()
    {
        if (StackGuard.IsLow)
        {
            StackGuard.Continue(SkipOne);
            return;
        }

        if (_current.Kind is TokenKind.OpenParen or TokenKind.OpenBrace or TokenKind.OpenBracket)
        {
            SkipBalanced();
        }
        else if (_current.Kind == TokenKind.TemplateHead)
        {
            SkipTemplate();
        }
        else
        {
            Advance();
        }
    }

    private void SkipBalanced()
    {
        Advance();

        while (_current.Kind is not (TokenKind.CloseParen or TokenKind.CloseBrace or TokenKind.CloseBracket or TokenKind.EndOfFile))
        {
            SkipOne();
        }

        Advance();
    }

    // `${A}-${B}`
    private void SkipTemplate()
    {
        do
        {
            Advance();
            ReadNested();
            _current = _tokenizer.ReScanTemplateContinuationAt(_current);
        }
        while (_current.Kind == TokenKind.TemplateMiddle);

        Advance();
    }

    private string GetString(in Token token) => token.Value ?? _tokenizer.GetText(token)[1..^1];

    private bool Check(TokenKind kind) => _current.Kind == kind;

    private bool Match(TokenKind kind)
    {
        if (_current.Kind != kind)
        {
            return false;
        }

        Advance();
        return true;
    }

    private void Advance() => _current = _tokenizer.Next();
}
