namespace NetPack.Graph.Visitors;

using System.Collections.Generic;
using System.Linq;
using NetPack.Syntax.Ast;

internal sealed partial class DecoratorLowering
{
    /// <summary>
    /// Lowers the decorators of TypeScript (<c>experimentalDecorators</c>). They are applied
    /// once the class exists: first to the members of the prototype, then to static ones, and
    /// at last to the class.
    /// </summary>
    private void LowerLegacy(Class cls, Result result)
    {
        var instance = new List<Expression>();
        var constructor = cls.Body.Members.OfType<MethodDefinition>().FirstOrDefault(m => m.MethodKind == MethodKind.Constructor);

        foreach (var member in cls.Body.Members)
        {
            var decorators = new List<Expression>();
            var (key, isComputed, isStatic) = member switch
            {
                MethodDefinition { MethodKind: not MethodKind.Constructor } method => (method.Key, method.Computed, method.Static),
                PropertyDefinition field => (field.Key, field.Computed, field.Static),
                _ => (null, false, false),
            };

            if (key is null)
            {
                continue;
            }

            decorators.AddRange(GetDecorators(member).Select(m => m.Expression));

            if (member is MethodDefinition { Value.Parameters: var parameters })
            {
                decorators.AddRange(GetParameterDecorators(parameters));
            }

            // They are not for private members.
            if (decorators.Count > 0 && key is not PrivateIdentifier)
            {
                if (isComputed && !IsConstant(key) && !IsVariable(result, key))
                {
                    // An accessor has a variable already, which is assigned in front of it.
                    if (key is AssignmentExpression { Left: Identifier known })
                    {
                        key = known;
                    }
                    else
                    {
                        var local = AddVariable(result, "key");
                        SetKey(member, Assign(Id(local), Call(Use("getKey"), (Expression)key)));
                        key = Id(local);
                    }
                }

                if (_options.HasMetadata)
                {
                    decorators.AddRange(GetMetadata(member, cls));
                }

                var target = isStatic ? (Expression)Id(cls.Local) : Member(Id(cls.Local), "prototype");
                // A field does not have a descriptor, as there is no instance yet.
                var descriptor = member is PropertyDefinition ? Undefined() : (Expression)new NullLiteral();
                (isStatic ? result.After : instance).Add(Call(Use("decorateLegacy"), Array(decorators), target, GetKey(key, isComputed), descriptor));
            }

            switch (member)
            {
                case MethodDefinition method:
                    method.Decorators = [];
                    break;
                case PropertyDefinition field:
                    field.Decorators = [];
                    break;
            }
        }

        result.After.InsertRange(0, instance);
        var classDecorators = cls.Decorators.Select(m => m.Expression).ToList();

        if (constructor is not null)
        {
            classDecorators.AddRange(GetParameterDecorators(constructor.Value.Parameters));
        }

        if (classDecorators.Count == 0)
        {
            return;
        }

        if (_options.HasMetadata && constructor is not null)
        {
            classDecorators.Add(CreateMetadata("design:paramtypes", GetParameterTypes(constructor.Value.Parameters)));
        }

        // Static members may use the class by its name.
        cls.Body.Members.Insert(0, Static(Assign(Id(cls.Local), new ThisExpression())));
        result.Replacement = () => Call(Use("decorateLegacy"), Array(classDecorators), Id(cls.Local));
    }

    private static void SetKey(Node member, Expression key)
    {
        if (member is MethodDefinition method)
        {
            method.Key = key;
        }
        else if (member is PropertyDefinition field)
        {
            field.Key = key;
        }
    }

    private IEnumerable<Expression> GetParameterDecorators(IList<Parameter> parameters)
        => parameters.SelectMany((parameter, index) => parameter.Decorators.Select(m
            => Call(Use("decorateParameter"), new NumericLiteral(index.ToString(System.Globalization.CultureInfo.InvariantCulture)), Ex(m.Expression))));

    // -- types -----------------------------------------------------------------

    private IEnumerable<Expression> GetMetadata(Node member, Class cls)
    {
        switch (member)
        {
            case PropertyDefinition field:
                yield return CreateMetadata("design:type", GetType(field.Type));
                break;
            case MethodDefinition { MethodKind: MethodKind.Method } method:
                yield return CreateMetadata("design:type", Id("Function"));
                yield return CreateMetadata("design:paramtypes", GetParameterTypes(method.Value.Parameters));
                yield return CreateMetadata("design:returntype", method.ReturnType is null ? method.Value.Async ? Id("Promise") : Undefined() : GetType(method.ReturnType));
                break;
            case MethodDefinition method:
                // Either of the two may have the type.
                var name = GetConstantKey(method.Key);
                var others = cls.Body.Members.OfType<MethodDefinition>().Where(m => m == method || (name is not null && m.MethodKind is MethodKind.Get or MethodKind.Set && m.Static == method.Static && GetConstantKey(m.Key) == name)).ToList();
                var setter = others.FirstOrDefault(m => m.MethodKind == MethodKind.Set);
                var type = setter?.Value.Parameters.FirstOrDefault()?.Type ?? others.FirstOrDefault(m => m.MethodKind == MethodKind.Get)?.ReturnType;
                yield return CreateMetadata("design:type", GetType(type));
                yield return CreateMetadata("design:paramtypes", setter is null ? Array([]) : GetParameterTypes(setter.Value.Parameters));
                break;
        }
    }

    private Expression CreateMetadata(string key, Expression value) => Call(Use("setMetadata"), Text(key), value);

    private Expression GetParameterTypes(IList<Parameter> parameters) => Array(parameters.Select(m => GetType(m.Type, m.Rest)));

    private Expression GetType(TypeRange? range, bool isRest = false)
    {
        var type = range is { } position ? _ast.Source[position.Start..position.End] : null;
        var name = TypeMetadata.GetName(type, isRest);

        switch (name)
        {
            case null:
                return Undefined();
            case "Object" or "String" or "Number" or "Boolean" or "Array" or "Function":
                return Id(name);
        }

        // Whether it is a class cannot be told from this file alone.
        var parts = name.Split('.');
        var value = parts.Skip(1).Aggregate((Expression)Id(parts[0]), Member);
        return Call(Use("getType"), new ArrowFunctionExpression([], value, false));
    }

    // -- fields ----------------------------------------------------------------

    /// <summary>
    /// Assigns the fields in the constructor. This is not the same as defining them, which
    /// would put them in front of an accessor that a decorator has added to the prototype.
    /// Without a value there is nothing to assign, i.e. the field disappears.
    /// </summary>
    private void AssignFields(Class cls)
    {
        var members = cls.Body.Members;
        var assignments = new List<Expression>();

        if (!members.Any(m => m is PropertyDefinition { Key: not PrivateIdentifier }))
        {
            return;
        }

        for (var i = 0; i < members.Count; i++)
        {
            if (members[i] is not PropertyDefinition { IsAmbient: false } field)
            {
                continue;
            }

            var key = field.Key;

            var target = new MemberExpression(new ThisExpression(), key is NumericLiteral or StringLiteral || field.Computed ? GetKey(key, true) : key, key is NumericLiteral or StringLiteral || field.Computed, false);

            if (field.Key is PrivateIdentifier)
            {
                // The name has to be declared anyway.
                if (!field.Static && field.Value is not null)
                {
                    assignments.Add(At(Assign(target, field.Value), field));
                    field.Value = null;
                }
            }
            else if (field.Value is null)
            {
                members.RemoveAt(i--);
            }
            else if (field.Static)
            {
                members[i] = At(Static(Assign(target, field.Value)), field);
            }
            else
            {
                assignments.Add(At(Assign(target, field.Value), field));
                members.RemoveAt(i--);
            }
        }

        if (assignments.Count == 0)
        {
            return;
        }

        var constructor = members.OfType<MethodDefinition>().FirstOrDefault(m => m.MethodKind == MethodKind.Constructor);
        var initializer = $"#{CreateName("fields")}";

        if (constructor is null)
        {
            members.Add(new PropertyDefinition(new PrivateIdentifier(initializer), Sequence(assignments), false, false, []));
            return;
        }

        // A method of its own, as the parameters of the constructor must not be visible.
        members.Add(new MethodDefinition(new PrivateIdentifier(initializer), Function([], [.. assignments.Select(m => new ExpressionStatement(m))]), MethodKind.Method, false, false, []));
        var body = constructor.Value.Body.Body;
        var index = constructor.InitializerIndex ?? FindInitializerIndex(body);
        body.Insert(index, new ExpressionStatement(new CallExpression(new MemberExpression(new ThisExpression(), new PrivateIdentifier(initializer), false, false), [], false)));
    }

    private static int FindInitializerIndex(IList<Statement> body)
    {
        for (var i = 0; i < body.Count; i++)
        {
            if (body[i] is ExpressionStatement { Expression: CallExpression { Callee: SuperExpression } })
            {
                return i + 1;
            }
        }

        return body.TakeWhile(m => m is ExpressionStatement { Expression: StringLiteral }).Count();
    }
}
