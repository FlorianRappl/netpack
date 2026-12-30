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
internal sealed partial class DecoratorLowering : LoweringRewriter
{
    private readonly DecoratorOptions _options;
    private bool _hasIgnored;

    private DecoratorLowering(SourceFile ast, DecoratorOptions options) : base(ast, DecoratorHelpers.ModuleName) => _options = options;

    /// <summary>Lowers all decorators of a module. Returns false if some were ignored, as
    /// the standard does not have any for parameters.</summary>
    public static bool Lower(SourceFile ast, DecoratorOptions options)
    {
        // Not by looking for an `@` in the source, as most comments have one.
        if (ast.MayHaveDecorators || options.AssignsFields)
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

        return Evaluate(body, parts, node);
    }

    private static Expression CreateClass(Class cls, string? name, Node origin)
    {
        // The class of a declaration that is assigned to its variable gets the name of it.
        var id = cls.Id is not null && cls.Id.Name == cls.Local ? null : cls.Id;
        var node = At(new ClassExpression(id, cls.SuperClass, cls.Body), origin);
        return Named(name ?? cls.Id?.Name, node);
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

    private static StaticBlock Static(params Expression[] expressions) => new([.. expressions.Select(m => new ExpressionStatement(m))]);

    private static bool IsConstant(Node key) => key is StringLiteral or NumericLiteral;

    private static Expression GetKey(Node key, bool computed) => key switch
    {
        Identifier id when !computed => Text(id.Name),
        Identifier id => Id(id.Name),
        StringLiteral text => Text(text.Value),
        _ => (Expression)key,
    };

    private string CreatePrivateName(Node key)
        => $"#{CreateName((key is Identifier or PrivateIdentifier ? GetConstantKey(key)!.TrimStart('#') : "x") + "_")}";

    private string AddVariable(Result result, string name, Expression? value = null)
    {
        var id = CreateName(name);
        result.Variables.Add(new VariableDeclarator(Id(id), value));
        return id;
    }

    // -- finders ---------------------------------------------------------------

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
