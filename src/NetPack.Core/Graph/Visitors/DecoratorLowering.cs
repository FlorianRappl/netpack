namespace NetPack.Graph.Visitors;

using System;
using System.Collections.Generic;
using System.Linq;
using NetPack.Syntax;
using NetPack.Syntax.Ast;

/// <summary>
/// Replaces decorators, which no JavaScript engine knows yet, by calls of the functions in
/// <see cref="DecoratorHelpers"/>. There are two kinds of them: those of the standard, and
/// those that TypeScript had before (<c>experimentalDecorators</c>). They look the same, but
/// get different arguments at a different time.
///
/// The pass adds an import, so it has to run before the dependencies are collected.
/// </summary>
internal sealed partial class DecoratorLowering : AstRewriter
{
    private readonly SourceFile _ast;
    private readonly DecoratorOptions _options;
    private readonly bool _isModule;
    private readonly SortedDictionary<string, string> _helpers = new(StringComparer.Ordinal);

    // The names that a class without one gets because of where it is.
    private readonly Dictionary<ClassExpression, string> _names = [];
    private int _count;
    private bool _hasIgnored;

    private DecoratorLowering(SourceFile ast, DecoratorOptions options)
    {
        _ast = ast;
        _options = options;
        _isModule = ast.Body.Any(JsVisitor.IsModuleSyntax)
            || !(ast.Source.Contains("require", StringComparison.Ordinal) || ast.Source.Contains("exports", StringComparison.Ordinal));
    }

    /// <summary>Lowers all decorators of a module. Returns false if some were ignored, as
    /// the standard does not have any for parameters.</summary>
    public static bool Lower(SourceFile ast, DecoratorOptions options)
    {
        if (ast.Source.Contains('@') || ast.Source.Contains("accessor", StringComparison.Ordinal) || options.AssignsFields)
        {
            var lowering = new DecoratorLowering(ast, options);
            lowering.Visit(ast);
            lowering.AddImport();
            return !lowering._hasIgnored;
        }

        return true;
    }

    /// <summary>What a class is turned into.</summary>
    private sealed class Result
    {
        /// <summary>The variables that are needed, along with their initial values.</summary>
        public List<VariableDeclarator> Variables { get; } = [];

        /// <summary>What has to happen once the class exists.</summary>
        public List<Expression> After { get; } = [];

        /// <summary>Provides the class if a decorator may have replaced it.</summary>
        public Func<Expression>? Replacement { get; set; }

        public bool IsEmpty => Variables.Count == 0 && After.Count == 0 && Replacement is null;
    }

    /// <summary>The common part of declarations and expressions.</summary>
    private sealed record Class(Identifier? Id, IList<Decorator> Decorators, ClassBody Body)
    {
        public Expression? SuperClass { get; set; }

        /// <summary>Refers to the class from the outside.</summary>
        public required string Local { get; init; }

        public required string Name { get; init; }
    }

    // -- where classes are -----------------------------------------------------

    protected override Node VisitSourceFile(SourceFile node)
    {
        base.VisitSourceFile(node);
        LowerDeclarations(node.Body);
        return node;
    }

    protected override Node VisitBlockStatement(BlockStatement node)
    {
        base.VisitBlockStatement(node);
        LowerDeclarations(node.Body);
        return node;
    }

    protected override Node VisitStaticBlock(StaticBlock node)
    {
        base.VisitStaticBlock(node);
        LowerDeclarations(node.Body);
        return node;
    }

    protected override Node VisitSwitchCase(SwitchCase node)
    {
        base.VisitSwitchCase(node);
        LowerDeclarations(node.Body);
        return node;
    }

    protected override Node VisitVariableDeclarator(VariableDeclarator node)
    {
        SetName(node.Init, node.Id);
        return base.VisitVariableDeclarator(node);
    }

    protected override Node VisitAssignmentExpression(AssignmentExpression node)
    {
        SetName(node.Right, node.Left);
        return base.VisitAssignmentExpression(node);
    }

    protected override Node VisitProperty(Property node)
    {
        if (!node.Computed && node.Value is Expression value)
        {
            SetName(value, node.Key);
        }

        return base.VisitProperty(node);
    }

    protected override Node VisitPropertyDefinition(PropertyDefinition node)
    {
        if (!node.Computed)
        {
            SetName(node.Value, node.Key);
        }

        return base.VisitPropertyDefinition(node);
    }

    protected override Node VisitExportDefaultDeclaration(ExportDefaultDeclaration node)
    {
        if (node.Declaration is ClassExpression { Id: null } value)
        {
            _names[value] = "default";
        }

        return base.VisitExportDefaultDeclaration(node);
    }

    private void SetName(Expression? value, Node target)
    {
        if (value is ClassExpression { Id: null } node && GetConstantKey(target) is { } name)
        {
            _names[node] = name;
        }
    }

    /// <summary>Replaces the declarations in a list of statements, as each of them may turn
    /// into several ones.</summary>
    private void LowerDeclarations(IList<Statement> body)
    {
        for (var i = 0; i < body.Count; i++)
        {
            var statement = body[i];
            var node = statement switch
            {
                ClassDeclaration declaration => declaration,
                ExportNamedDeclaration { Declaration: ClassDeclaration declaration } => declaration,
                ExportDefaultDeclaration { Declaration: ClassDeclaration declaration } => declaration,
                _ => null,
            };

            if (node is null)
            {
                continue;
            }

            var isDefault = statement is ExportDefaultDeclaration;
            var local = node.Id?.Name ?? (node.Decorators.Count > 0 || HasDecorators(node.Body) ? CreateName("default") : "");
            var cls = new Class(node.Id, node.Decorators, node.Body)
            {
                SuperClass = node.SuperClass,
                Local = local,
                Name = node.Id?.Name ?? "default",
            };
            var result = Lower(cls);
            node.Decorators = [];

            if (result.IsEmpty)
            {
                node.SuperClass = cls.SuperClass;
                continue;
            }

            var lowered = new List<Statement>();

            if (result.Variables.Count > 0)
            {
                lowered.Add(new VariableStatement(VariableKind.Let, result.Variables));
            }

            if (result.Replacement is null && node.Id is not null)
            {
                node.SuperClass = cls.SuperClass;
                lowered.Add(statement);
            }
            else
            {
                // Within the class its name has to stand for the replacement, too.
                var value = CreateClass(cls, node.Id is null ? cls.Name : null, node);
                lowered.Add(At(new VariableStatement(VariableKind.Let, [new VariableDeclarator(Id(local), null)]), node));
                lowered.Add(At(new ExpressionStatement(Assign(Id(local), value)), node));
            }

            lowered.AddRange(result.After.Select(m => new ExpressionStatement(m)));

            if (result.Replacement is { } replacement)
            {
                lowered.Add(new ExpressionStatement(Assign(Id(local), replacement())));
            }

            if (!lowered.Contains(statement) && statement is not ClassDeclaration)
            {
                lowered.Add(At(new ExportNamedDeclaration(null, [new ExportSpecifier(Id(local), Id(isDefault ? "default" : local), false)], null, false), statement));
            }

            body.RemoveAt(i);

            foreach (var item in lowered)
            {
                body.Insert(i++, item);
            }

            i--;
        }
    }

    protected override Node VisitClassExpression(ClassExpression node)
    {
        base.VisitClassExpression(node);
        var name = _names.GetValueOrDefault(node);
        var needsName = node.Id is null && (node.Decorators.Count > 0 || HasDecorators(node.Body));
        var cls = new Class(node.Id, node.Decorators, node.Body)
        {
            SuperClass = node.SuperClass,
            Local = node.Id?.Name ?? (needsName ? CreateName("class") : ""),
            Name = node.Id?.Name ?? name ?? "",
        };
        var result = Lower(cls);
        node.SuperClass = cls.SuperClass;
        node.Decorators = [];

        if (result.IsEmpty)
        {
            return node;
        }

        // The variables belong to a single evaluation of the expression, e.g. in a loop.
        var parts = result.Variables.SelectMany(m => m.Init is { } init ? new[] { init } : []).Append(node.SuperClass).ToList();
        var body = new List<Statement>();

        if (result.Variables.Count > 0)
        {
            body.Add(new VariableStatement(VariableKind.Let, result.Variables));
        }

        if (result.After.Count == 0 && result.Replacement is null)
        {
            body.Add(new ReturnStatement(CreateClass(cls, node.Id is null ? cls.Name : null, node)));
        }
        else
        {
            body.Add(new VariableStatement(VariableKind.Let, [new VariableDeclarator(Id(cls.Local), null)]));
            body.Add(new ExpressionStatement(Assign(Id(cls.Local), CreateClass(cls, node.Id is null ? cls.Name : null, node))));
            body.AddRange(result.After.Select(m => new ExpressionStatement(m)));
            body.Add(new ReturnStatement(result.Replacement is { } replacement ? Assign(Id(cls.Local), replacement()) : Id(cls.Local)));
        }

        if (parts.Any(m => SuspensionFinder.Contains(m, out var isYield) && isYield))
        {
            var generator = new FunctionExpression(null, [], new BlockStatement(body), async: parts.Any(m => SuspensionFinder.Contains(m, out var isYield) && !isYield), generator: true);
            return At(new YieldExpression(Call(Member(new ParenthesizedExpression(generator), "call"), new ThisExpression()), delegated: true), node);
        }

        var isAsync = parts.Any(m => SuspensionFinder.Contains(m, out _));
        var call = Call(new ArrowFunctionExpression([], new BlockStatement(body), isAsync));
        return At<Expression>(isAsync ? new AwaitExpression(call) : call, node);
    }

    /// <summary>
    /// Creates the class itself. A name that comes from the outside is given to it by means
    /// of a property, in the way that <c>{ name: class { } }</c> does.
    /// </summary>
    private static Expression CreateClass(Class cls, string? name, Node origin)
    {
        // The class of a declaration that is assigned to its variable gets the name of it.
        var id = cls.Id is not null && cls.Id.Name == cls.Local ? null : cls.Id;
        var node = At(new ClassExpression(id, cls.SuperClass, cls.Body), origin);
        name ??= cls.Id?.Name;
        return name is { Length: > 0 }
            ? new MemberExpression(new ObjectExpression([new Property(Text(name), node, PropertyKind.Init, false, false, false)]), Text(name), true, false)
            : node;
    }

    // -- the class -------------------------------------------------------------

    private static bool HasDecorators(ClassBody body) => body.Members.Any(m => GetDecorators(m).Count > 0
        || m is MethodDefinition { Value.Parameters: var parameters } && parameters.Any(p => p.Decorators.Count > 0));

    private static IList<Decorator> GetDecorators(Node member) => member switch
    {
        MethodDefinition method => method.Decorators,
        PropertyDefinition field => field.Decorators,
        _ => [],
    };

    private Result Lower(Class cls)
    {
        var result = new Result();
        var isDecorated = cls.Decorators.Count > 0 || HasDecorators(cls.Body);

        if (_options.IsLegacy)
        {
            if (_options.AssignsFields && cls.Body.Members.Any(m => m is PropertyDefinition { Computed: true, IsAmbient: false } field && !IsConstant(field.Key)))
            {
                HoistKeys(cls, result);
            }

            LowerAccessors(cls, result);

            if (isDecorated)
            {
                LowerLegacy(cls, result);
            }

            if (_options.AssignsFields)
            {
                AssignFields(cls);
            }
        }
        else if (isDecorated)
        {
            _hasIgnored |= cls.Body.Members.Any(m => m is MethodDefinition { Value.Parameters: var parameters } && parameters.Any(p => p.Decorators.Count > 0));
            LowerStandard(cls, result);
        }
        else
        {
            LowerAccessors(cls, result);
        }

        // There is nothing that a declared field stands for.
        for (var i = cls.Body.Members.Count - 1; i >= 0; i--)
        {
            if (cls.Body.Members[i] is PropertyDefinition { IsAmbient: true })
            {
                cls.Body.Members.RemoveAt(i);
            }
        }

        return result;
    }

    /// <summary>Evaluates all computed keys in front of the class. Those of fields that are
    /// assigned later on have no other place, and all others have to stay in order.</summary>
    private void HoistKeys(Class cls, Result result)
    {
        foreach (var member in cls.Body.Members)
        {
            if (member is MethodDefinition { Computed: true } method && !IsConstant(method.Key))
            {
                method.Key = Id(AddVariable(result, "key", Call(Use("getKey"), (Expression)method.Key)));
            }
            else if (member is PropertyDefinition { Computed: true } field && !IsConstant(field.Key))
            {
                field.Key = Id(AddVariable(result, "key", Call(Use("getKey"), (Expression)field.Key)));
            }
        }
    }

    private static bool IsVariable(Result result, Node key)
        => key is Identifier id && result.Variables.Any(m => m.Id is Identifier other && other.Name == id.Name);

    /// <summary>Turns each <c>accessor</c> into a private field with a getter and a setter,
    /// which takes over the decorators.</summary>
    private void LowerAccessors(Class cls, Result result)
    {
        var members = cls.Body.Members;

        for (var i = 0; i < members.Count; i++)
        {
            if (members[i] is not PropertyDefinition { Accessor: true } node)
            {
                continue;
            }

            var key = node.Key;

            if (node.Computed && !IsConstant(key) && !IsVariable(result, key))
            {
                // Both have the same key, which must not be evaluated twice.
                var name = AddVariable(result, "key");
                key = Assign(Id(name), Call(Use("getKey"), (Expression)key));
                node.Key = Id(name);
            }

            var storage = CreatePrivateName(node.Key);
            var owner = node.Static && cls.Local.Length > 0 && cls.Decorators.Count == 0 ? Id(cls.Local) : (Expression)new ThisExpression();
            members[i] = At(new PropertyDefinition(new PrivateIdentifier(storage), node.Value, false, node.Static, []), node);
            members.Insert(++i, CreateGetter(key, node, new MemberExpression(owner, new PrivateIdentifier(storage), false, false), node.Decorators, node.Type));
            members.Insert(++i, CreateSetter(node.Key, node, Assign(new MemberExpression(owner is ThisExpression ? new ThisExpression() : Id(cls.Local), new PrivateIdentifier(storage), false, false), Id("value"))));
        }
    }

    private static MethodDefinition CreateGetter(Node key, PropertyDefinition node, Expression value, IList<Decorator> decorators, TypeRange? type = null)
        => At(new MethodDefinition(key, Function([], new ReturnStatement(value)), MethodKind.Get, node.Computed, node.Static, decorators) { ReturnType = type }, node);

    private static MethodDefinition CreateSetter(Node key, PropertyDefinition node, Expression value)
        => At(new MethodDefinition(key, Function(["value"], new ExpressionStatement(value)), MethodKind.Set, node.Computed, node.Static, []), node);

    // -- nodes -----------------------------------------------------------------

    private static T At<T>(T node, Node origin) where T : Node
    {
        (node.Start, node.End) = (origin.Start, origin.End);
        return node;
    }

    private static Identifier Id(string name) => new(name);

    private static StringLiteral Text(string value) => new(value, value);

    private static CallExpression Call(Expression callee, params Expression[] arguments) => new(callee, [.. arguments], false);

    private static MemberExpression Member(Expression target, string name) => new(target, Id(name), false, false);

    private static AssignmentExpression Assign(Expression target, Expression value) => new(TokenKind.Equals, target, value);

    private static FunctionExpression Function(string[] parameters, params Statement[] body)
        => new(null, [.. parameters.Select(m => new Parameter(Id(m), null, false))], new BlockStatement([.. body]), false, false);

    private static StaticBlock Static(params Expression[] expressions) => new([.. expressions.Select(m => new ExpressionStatement(m))]);

    private static Expression Array(IEnumerable<Expression> elements) => new ArrayExpression([.. elements]);

    private static UnaryExpression Undefined() => new(TokenKind.VoidKeyword, new NumericLiteral("0"));

    private static bool IsConstant(Node key) => key is StringLiteral or NumericLiteral;

    /// <summary>Provides the name of a member unless it is not known until it is evaluated.</summary>
    private static string? GetConstantKey(Node key) => key switch
    {
        Identifier id => id.Name,
        PrivateIdentifier id => id.Name.StartsWith('#') ? id.Name : $"#{id.Name}",
        StringLiteral text => text.Value,
        _ => null,
    };

    private static Expression GetKey(Node key, bool computed) => key switch
    {
        Identifier id when !computed => Text(id.Name),
        Identifier id => Id(id.Name),
        StringLiteral text => Text(text.Value),
        _ => (Expression)key,
    };

    private string CreateName(string name)
    {
        string result;

        do
        {
            result = $"_{name}{(_count == 0 ? "" : _count.ToString(System.Globalization.CultureInfo.InvariantCulture))}";
            _count++;
        }
        while (_ast.Source.Contains(result, StringComparison.Ordinal));

        return result;
    }

    private string CreatePrivateName(Node key)
        => $"#{CreateName((key is Identifier or PrivateIdentifier ? GetConstantKey(key)!.TrimStart('#') : "x") + "_")}";

    private string AddVariable(Result result, string name, Expression? value = null)
    {
        var id = CreateName(name);
        result.Variables.Add(new VariableDeclarator(Id(id), value));
        return id;
    }

    // -- helpers ---------------------------------------------------------------

    private Expression Use(string name)
    {
        if (!_helpers.TryGetValue(name, out var local))
        {
            local = $"_{name}";

            while (_ast.Source.Contains(local, StringComparison.Ordinal))
            {
                local = $"_{local}";
            }

            _helpers[name] = local;
        }

        return Id(local);
    }

    private void AddImport()
    {
        if (_helpers.Count == 0)
        {
            return;
        }

        var source = Text(DecoratorHelpers.ModuleName);
        // An import would make a different kind of module out of a CommonJS one.
        Statement statement = _isModule
            ? new ImportDeclaration([.. _helpers.Select(m => new ImportSpecifier(Id(m.Key), Id(m.Value), false))], source, false)
            : new VariableStatement(VariableKind.Const, [new VariableDeclarator(
                new ObjectExpression([.. _helpers.Select(m => new Property(Id(m.Key), Id(m.Value), PropertyKind.Init, false, false, false))]),
                Call(Id("require"), source))]);
        _ast.Body.Insert(_ast.Body.TakeWhile(m => m is ExpressionStatement { Expression: StringLiteral }).Count(), statement);
    }

    // -- finders ---------------------------------------------------------------

    /// <summary>Looks for an <c>await</c> or <c>yield</c> of the function that contains the
    /// expression.</summary>
    private sealed class SuspensionFinder : AstRewriter
    {
        private bool _isAwait;
        private bool _isYield;

        public static bool Contains(Expression? node, out bool isYield)
        {
            var finder = new SuspensionFinder();
            finder.Visit(node);
            isYield = finder._isYield;
            return finder._isAwait || finder._isYield;
        }

        protected override Node Dispatch(Node node)
        {
            switch (node)
            {
                case FunctionExpression or ArrowFunctionExpression or ClassExpression:
                    return node;
                case AwaitExpression:
                    _isAwait = true;
                    break;
                case YieldExpression:
                    _isYield = true;
                    break;
            }

            return base.Dispatch(node);
        }
    }

    private sealed class PrivateNameFinder : AstRewriter
    {
        private bool _found;

        public static bool Contains(Node node)
        {
            var finder = new PrivateNameFinder();
            finder.Visit(node);
            return finder._found;
        }

        protected override Node Dispatch(Node node)
        {
            _found |= node is PrivateIdentifier or MemberExpression { Property: PrivateIdentifier } or BinaryExpression { Left: PrivateIdentifier };
            return base.Dispatch(node);
        }
    }

    /// <summary>Replaces <c>this</c>, but not that of the functions and classes inside.</summary>
    private sealed class ThisRewriter(Func<Expression> create) : AstRewriter
    {
        protected override Node Dispatch(Node node) => node switch
        {
            ThisExpression => create(),
            FunctionExpression or FunctionDeclaration or ClassBody => node,
            _ => base.Dispatch(node),
        };

        protected override Node VisitProperty(Property node)
        {
            // A method is a function by itself.
            if (node.Computed)
            {
                node.Key = Nd(node.Key);
            }

            node.Value = NdOpt(node.Value);
            return node;
        }
    }
}

/// <summary>What the project says about decorators, see <see cref="TsConfigOptions"/>.</summary>
/// <param name="IsLegacy">Use those that TypeScript had before the standard.</param>
/// <param name="HasMetadata">Provide the types of what they are applied to.</param>
/// <param name="AssignsFields">Assign the fields instead of defining them.</param>
internal readonly record struct DecoratorOptions(bool IsLegacy, bool HasMetadata, bool AssignsFields)
{
    public string GetHashKey() => $"{(IsLegacy ? 1 : 0)}{(HasMetadata ? 1 : 0)}{(AssignsFields ? 1 : 0)}";
}
