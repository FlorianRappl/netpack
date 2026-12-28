namespace NetPack.Graph.Visitors;

using System.Collections.Generic;
using System.Linq;
using NetPack.Syntax;
using NetPack.Syntax.Ast;

internal sealed partial class DecoratorLowering
{
    /// <summary>A decorated member, whose decorators are in the variable
    /// <paramref name="Decorators"/> and whose outcome is in <paramref name="Local"/>.</summary>
    private sealed record Element(string Local, Expression Decorators, string Kind, Node Key, bool IsComputed, bool IsStatic, string? Original);

    /// <summary>
    /// Lowers the decorators of the standard. The order of evaluation is like this: first the
    /// decorators along with the computed keys, then they are applied to the methods and
    /// accessors, to the fields, and to the class. All of the latter is done by a block at
    /// the start of the class, where the methods exist, but the static fields do not.
    /// </summary>
    private void LowerStandard(Class cls, Result result)
    {
        var state = AddVariable(result, "state");
        var members = new List<Node>();
        var elements = new List<Element>();
        var statements = new List<Expression>();
        var isReplaced = cls.Decorators.Count > 0;
        var isSimple = cls.SuperClass is null or Identifier or NullLiteral;
        var evaluated = new List<Expression>();
        Expression? classDecorators = null;

        if (isReplaced)
        {
            classDecorators = Id(AddVariable(result, "decorators", CreateDecorators(cls.Decorators)));
        }

        // What runs before the next field gets its value.
        var pendingInstance = new List<Expression>();
        var pendingStatic = new List<Expression>();

        if (cls.Body.Members.Any(m => IsDecoratedFunction(m, false)))
        {
            pendingInstance.Add(Call(Use("run"), new ThisExpression(), Member(Id(state), "instance")));
        }

        foreach (var member in cls.Body.Members)
        {
            switch (member)
            {
                case PropertyDefinition { IsAmbient: true }:
                    break;
                case StaticBlock block:
                    Flush(true);
                    ReplaceThis(block);
                    members.Add(block);
                    break;
                case MethodDefinition method:
                    if (method.Decorators.Count == 0 || method.MethodKind == MethodKind.Constructor)
                    {
                        method.Key = Evaluate(method.Key, method.Computed);
                        method.Decorators = [];
                        members.Add(method);
                    }
                    else
                    {
                        AddMethod(method);
                    }

                    break;
                case PropertyDefinition field:
                    AddField(field);
                    break;
                default:
                    members.Add(member);
                    break;
            }
        }

        Flush(false);
        Flush(true);

        if (isReplaced)
        {
            members.Add(Static(Call(Use("run"), Target(), Member(Id(state), "class"))));
        }

        // Without a base class (or with one that has a name) it does not matter whether
        // this happens before or after it is evaluated.
        if (!isSimple && evaluated.Count > 0)
        {
            var parent = AddVariable(result, "base");
            cls.SuperClass = new ParenthesizedExpression(new SequenceExpression([Assign(Id(parent), cls.SuperClass!), .. evaluated, Id(parent)]));
        }

        statements.Add(Assign(Id(state), Call(Use("begin"), new ThisExpression())));

        // First the functions, then the fields, and in both cases those of the class itself
        // before those of the instances.
        foreach (var element in elements.OrderBy(m => m.Kind == "field").ThenBy(m => !m.IsStatic))
        {
            statements.Add(Assign(Id(element.Local), Apply(element, state)));
        }

        var finish = isReplaced ? Call(Use("finish"), Id(state), Text(cls.Name), classDecorators!) : Call(Use("finish"), Id(state));
        // From now on there is something that the name stands for.
        statements.Add(isReplaced ? Assign(Id(cls.Local), finish) : finish);

        if (cls.Body.Members.Any(m => IsDecoratedFunction(m, true)) || elements.Any(m => m.IsStatic && m.Kind != "field"))
        {
            statements.Add(Call(Use("run"), Target(), Member(Id(state), "static")));
        }

        members.Insert(0, Static([.. statements]));
        cls.Body.Members = members;

        if (isReplaced)
        {
            result.Replacement = Target;
        }

        Expression Target() => Member(Id(state), "target");

        // Static fields belong to whatever replaced the class.
        void ReplaceThis(Node node)
        {
            if (isReplaced)
            {
                new ThisRewriter(Target).Visit(node);
            }
        }

        void Flush(bool isStatic)
        {
            var pending = isStatic ? pendingStatic : pendingInstance;

            if (pending.Count > 0)
            {
                members.Add(isStatic
                    ? Static([.. pending])
                    // Runs right behind the call of `super`, wherever that is.
                    : new PropertyDefinition(new PrivateIdentifier($"#{CreateName("run")}"), Sequence(pending), false, false, []));
                pending.Clear();
            }
        }

        // Moves an expression to where it gets its value independent of the class.
        string Hoist(string name, Expression value)
        {
            if (isSimple)
            {
                return AddVariable(result, name, value);
            }

            var local = AddVariable(result, name);
            evaluated.Add(Assign(Id(local), value));
            return local;
        }

        Node Evaluate(Node key, bool isComputed)
            => isComputed && !IsConstant(key) ? Id(Hoist("key", Call(Use("getKey"), (Expression)key))) : key;

        Expression HoistDecorators(IList<Decorator> decorators)
        {
            var value = CreateDecorators(decorators);
            // Only the class itself can use its private names.
            return PrivateNameFinder.Contains(value) ? value : Id(Hoist("decorators", value));
        }

        void AddMethod(MethodDefinition method)
        {
            var kind = method.MethodKind switch
            {
                MethodKind.Get => "getter",
                MethodKind.Set => "setter",
                _ => "method",
            };
            var original = default(string);
            var decorators = HoistDecorators(method.Decorators);
            method.Key = Evaluate(method.Key, method.Computed);
            var local = AddVariable(result, "element");
            method.Decorators = [];

            if (method.Key is PrivateIdentifier key)
            {
                // A private method cannot be replaced, so it is a public one until the
                // decorators have been applied. The private name refers to the result.
                original = CreateName("private");
                var call = Member(Member(Id(local), "descriptor"), kind == "getter" ? "get" : kind == "setter" ? "set" : "value");
                members.Add(At(new MethodDefinition(Text(original), method.Value, method.MethodKind, false, method.Static, []), method));
                method = At(kind switch
                {
                    "getter" => new MethodDefinition(key, Function([], new ReturnStatement(Call(Member(call, "call"), new ThisExpression()))), MethodKind.Get, false, method.Static, []),
                    "setter" => new MethodDefinition(key, Function(["value"], new ExpressionStatement(Call(Member(call, "call"), new ThisExpression(), Id("value")))), MethodKind.Set, false, method.Static, []),
                    _ => new MethodDefinition(key, Function([], new ReturnStatement(call)), MethodKind.Get, false, method.Static, []),
                }, method);
            }

            members.Add(method);
            elements.Add(new Element(local, decorators, kind, method.Key, method.Computed, method.Static, original));
        }

        void AddField(PropertyDefinition field)
        {
            var pending = field.Static ? pendingStatic : pendingInstance;
            var local = default(string);

            if (field.Static && field.Value is not null)
            {
                // Not a rewrite of the children only, as it can be `this` itself.
                field.Value = isReplaced ? (Expression)new ThisRewriter(Target).Visit(field.Value)! : field.Value;
            }

            var decorators = field.Decorators.Count > 0 ? HoistDecorators(field.Decorators) : null;
            field.Key = Evaluate(field.Key, field.Computed);

            if (decorators is not null)
            {
                var original = field.Accessor && field.Key is PrivateIdentifier ? CreateName("private") : null;
                local = AddVariable(result, "element");
                elements.Add(new Element(local, decorators, field.Accessor ? "accessor" : "field", field.Key, field.Computed, field.Static, original));

                var receiver = field.Static && isReplaced ? Target() : new ThisExpression();
                var value = Call(Use("initialize"), field.Value is null ? [receiver, Id(local)] : [receiver, Id(local), Name(field)]);
                field.Value = Sequence([.. pending, value]);
                pending.Clear();
                pending.Add(Call(Use("run"), field.Static && isReplaced ? Target() : new ThisExpression(), Member(Id(local), "extra")));
                field.Decorators = [];
            }
            else
            {
                Flush(field.Static);
            }

            if (!field.Accessor)
            {
                members.Add(field);
                return;
            }

            var storage = CreatePrivateName(field.Key);
            members.Add(At(new PropertyDefinition(new PrivateIdentifier(storage), field.Value, false, field.Static, []), field));
            Expression Storage() => new MemberExpression(field.Static ? Member(Id(state), "original") : new ThisExpression(), new PrivateIdentifier(storage), false, false);

            if (local is not null && field.Key is PrivateIdentifier)
            {
                var publicKey = Text(elements[^1].Original!);
                members.Add(CreateGetter(publicKey, field, Storage(), []));
                members.Add(CreateSetter(publicKey, field, Assign(Storage(), Id("value"))));
                members.Add(CreateGetter(field.Key, field, Call(Member(Member(Member(Id(local), "descriptor"), "get"), "call"), new ThisExpression()), []));
                members.Add(CreateSetter(field.Key, field, Call(Member(Member(Member(Id(local), "descriptor"), "set"), "call"), new ThisExpression(), Id("value"))));
            }
            else
            {
                members.Add(CreateGetter(field.Key, field, Storage(), []));
                members.Add(CreateSetter(field.Key, field, Assign(Storage(), Id("value"))));
            }
        }
    }

    private static bool IsDecoratedFunction(Node member, bool isStatic) => member switch
    {
        MethodDefinition { MethodKind: not MethodKind.Constructor } method => method.Static == isStatic && method.Decorators.Count > 0,
        PropertyDefinition { Accessor: true } field => field.Static == isStatic && field.Decorators.Count > 0,
        _ => false,
    };

    private static Expression Sequence(IReadOnlyList<Expression> expressions)
        => expressions.Count == 1 ? expressions[0] : new ParenthesizedExpression(new SequenceExpression([.. expressions]));

    /// <summary>A function without a name gets that of the field. As it is now the argument of
    /// a call instead, it needs an object to get it from.</summary>
    private static Expression Name(PropertyDefinition field)
    {
        var value = field.Value!;
        var isNamed = value is ArrowFunctionExpression or FunctionExpression { Id: null } or ClassExpression { Id: null };

        if (!isNamed)
        {
            return value;
        }

        Expression Key() => field.Key is PrivateIdentifier ? Text(GetConstantKey(field.Key)!) : GetKey(field.Key, field.Computed);
        var isComputed = field.Computed && !IsConstant(field.Key);
        return new MemberExpression(new ObjectExpression([new Property(Key(), value, PropertyKind.Init, isComputed, false, false)]), Key(), true, false);
    }

    private Expression CreateDecorators(IEnumerable<Decorator> decorators) => Array(decorators.Select(m => m.Expression switch
    {
        // `@a.b` is called as a method of `a`.
        MemberExpression { Optional: false, Property: Identifier or StringLiteral, Object: not SuperExpression } member when !_options.IsLegacy
            => Call(Use("bind"), member.Object, GetKey(member.Property, member.Computed)),
        var expression => expression,
    }));

    private CallExpression Apply(Element element, string state)
    {
        var arguments = new List<Expression>
        {
            Id(state), element.Decorators, Text(element.Kind),
            element.Key is PrivateIdentifier ? Text(GetConstantKey(element.Key)!) : GetKey(element.Key, element.IsComputed),
            new BooleanLiteral(element.IsStatic),
        };

        if (element.Key is PrivateIdentifier key)
        {
            var access = new List<Node> { Function("has", [], new BinaryExpression(TokenKind.InKeyword, new PrivateIdentifier(key.Name), Id("target"))) };

            if (element.Kind != "setter")
            {
                access.Add(Function("get", [], Private()));
            }

            if (element.Kind is not ("getter" or "method"))
            {
                access.Add(Function("set", ["value"], Assign(Private(), Id("value"))));
            }

            arguments.Add(new ObjectExpression(access));

            if (element.Original is not null)
            {
                arguments.Add(Text(element.Original));
            }

            Expression Private() => new MemberExpression(Id("target"), new PrivateIdentifier(key.Name), false, false);
        }

        return Call(Use("decorate"), [.. arguments]);

        static Property Function(string name, string[] parameters, Expression value) => new(Id(name), new ArrowFunctionExpression(
            [.. parameters.Prepend("target").Select(m => new Parameter(Id(m), null, false))], value, false), PropertyKind.Init, false, false, false);
    }
}
