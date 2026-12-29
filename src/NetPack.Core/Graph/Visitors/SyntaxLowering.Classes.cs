namespace NetPack.Graph.Visitors;

using System;
using System.Collections.Generic;
using System.Linq;
using NetPack.Graph;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using Node = NetPack.Syntax.Ast.Node;

/// <summary>
/// The part for classes. Fields are assigned by the constructor, and private members live
/// in a <c>WeakMap</c>. Functions of the class are used for everything that depends on being
/// inside of it, i.e. on <c>this</c>, <c>super</c> and its name. They are removed from the
/// class once it exists, before anybody can see them:
///
/// <code>
/// let _x = new WeakMap(), _static;
/// class A {
///   constructor() { add(this, _x, 1); }
///   static _static() { define(this, "y", new A()); }
/// }
/// _static = take(A, "_static"), _static.call(A);
/// </code>
/// </summary>
internal sealed partial class SyntaxLowering
{
    // What is private in the classes around, from the outermost one to the innermost one. A
    // name that stays as it is does not have a value.
    private readonly List<Dictionary<string, PrivateName?>> _privates = [];
    private int _loweredClasses;

    private sealed class PrivateName
    {
        /// <summary>The variable that knows the objects with the member, and for a field also
        /// its values.</summary>
        public required string Store { get; init; }

        public bool IsField { get; init; }

        public string? Method { get; set; }

        public string? Getter { get; set; }

        public string? Setter { get; set; }
    }

    private sealed class ClassResult
    {
        public List<VariableDeclarator> Variables { get; } = [];

        public List<Expression> After { get; } = [];

        public bool IsEmpty => Variables.Count == 0 && After.Count == 0;
    }

    // -- private members -------------------------------------------------------

    private static string GetName(PrivateIdentifier id) => id.Name.TrimStart('#');

    private PrivateName? FindPrivate(PrivateIdentifier id)
    {
        if (_loweredClasses > 0)
        {
            for (var i = _privates.Count - 1; i >= 0; i--)
            {
                if (_privates[i].TryGetValue(GetName(id), out var name))
                {
                    return name;
                }
            }
        }

        return null;
    }

    /// <summary>Finds the private member that an expression refers to, unless it is not to be
    /// lowered.</summary>
    private PrivateName? FindPrivate(Expression node)
        => _loweredClasses > 0 && Unwrap(node) is MemberExpression { Property: PrivateIdentifier id, Optional: false } member && !HasOptional(member) ? FindPrivate(id) : null;

    private static MemberExpression GetMember(Expression node) => (MemberExpression)Unwrap(node);

    private bool IsPrivate(Expression node) => node is MemberExpression { Property: PrivateIdentifier id } && FindPrivate(id) is not null;

    /// <summary>Provides the value of a member, whose parts have been visited.</summary>
    private Expression GetValue(Expression node)
        => node is MemberExpression { Property: PrivateIdentifier id } member && FindPrivate(id) is { } name ? At(CreateGet(member.Object, name), node) : node;

    private CallExpression CreateGet(Expression target, PrivateName name)
        => name.IsField ? Call(Use("get"), target, Id(name.Store))
            : name.Method is { } method ? Call(Use("method"), target, Id(name.Store), Id(method))
            : Call(Use("read"), target, Id(name.Store), name.Getter is { } getter ? Id(getter) : Undefined());

    private CallExpression CreateSet(Expression target, PrivateName name, Expression value)
        => name.IsField ? Call(Use("set"), target, Id(name.Store), value)
            : Call(Use("write"), target, Id(name.Store), name.Setter is { } setter ? Id(setter) : Undefined(), value);

    /// <summary>Visits what gets a value: a variable, a member, or a pattern that consists of
    /// these. A declaration is also possible, e.g. in loops.</summary>
    private Node VisitTarget(Node node)
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(static m => m.self.VisitTarget(m.node), (self: this, node));
        }

        switch (node)
        {
            case ParenthesizedExpression inner:
                inner.Expression = (Expression)VisitTarget(inner.Expression);
                return inner;
            case MemberExpression member when FindPrivate(member) is { } name:
                var target = Capture(Ex(member.Object), out var first);
                var value = CreateName("value");
                var assign = new ArrowFunctionExpression([new Parameter(Id(value), null, false)], CreateSet(target(), name, Id(value)), false);
                var reference = Member(Call(Use("ref"), assign), "_");

                if (first is ParenthesizedExpression)
                {
                    // It has its own variable, as others may be assigned before.
                    reference.Object = new ParenthesizedExpression(new SequenceExpression([first, reference.Object]));
                }

                return At(reference, member);
            case AssignmentExpression { Operator: TokenKind.Equals } initialized:
                SetName(initialized.Right, initialized.Left);
                initialized.Left = (Expression)VisitTarget(initialized.Left);
                initialized.Right = Ex(initialized.Right);
                return initialized;
            case SpreadElement rest:
                rest.Argument = (Expression)VisitTarget(rest.Argument);
                return rest;
            case ArrayExpression list:
                for (var i = 0; i < list.Elements.Count; i++)
                {
                    list.Elements[i] = list.Elements[i] is { } element ? (Expression)VisitTarget(element) : null;
                }
                return list;
            case ObjectExpression properties:
                foreach (var item in properties.Properties)
                {
                    if (item is Property property)
                    {
                        property.Key = Nd(property.Key);

                        if (!ReferenceEquals(property.Key, property.Value) && property.Value is { } part)
                        {
                            property.Value = VisitTarget(part);
                        }
                    }
                    else
                    {
                        VisitTarget(item);
                    }
                }
                return properties;
            default:
                return Nd(node);
        }
    }

    // -- where classes are -----------------------------------------------------

    protected override Node VisitSourceFile(SourceFile node)
    {
        RewriteStatements(node.Body);
        Declare(node.Body, _scope.Names);
        return node;
    }

    protected override Node VisitBlockStatement(BlockStatement node)
    {
        RewriteStatements(node.Body);
        return node;
    }

    protected override Node VisitSwitchCase(SwitchCase node)
    {
        node.Test = ExOpt(node.Test);
        RewriteStatements(node.Body);
        return node;
    }

    protected override Node VisitStaticBlock(StaticBlock node)
    {
        var scope = EnterFunction(out var wasDetached);
        RewriteStatements(node.Body);
        Declare(node.Body, LeaveFunction(scope, wasDetached));
        return node;
    }

    // The values of fields are functions by themselves, while computed keys are not.
    protected override Node VisitPropertyDefinition(PropertyDefinition node)
    {
        if (!node.Computed)
        {
            SetName(node.Value, node.Key);
        }

        node.Key = Nd(node.Key);
        VisitDetached(() => node.Value = ExOpt(node.Value));
        return node;
    }

    private void RewriteStatements(IList<Statement> body)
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
                body[i] = St(statement);
                continue;
            }

            if (node.Id is null)
            {
                // Without a name there is no way to refer to it, apart from an expression.
                var value = At(new ClassExpression(null, node.SuperClass, node.Body), node);
                _names[value] = "default";
                var lowered = Ex(value);

                if (!ReferenceEquals(lowered, value))
                {
                    ((ExportDefaultDeclaration)statement).Declaration = lowered;
                }
                else
                {
                    node.SuperClass = value.SuperClass;
                }

                continue;
            }

            var superClass = node.SuperClass;
            var result = LowerClass(ref superClass, node.Body, node.Id.Name);
            node.SuperClass = superClass;

            if (result.Variables.Count > 0)
            {
                body.Insert(i++, new VariableStatement(VariableKind.Let, result.Variables));
            }

            foreach (var expression in result.After)
            {
                body.Insert(++i, At(new ExpressionStatement(expression), node));
            }
        }
    }

    protected override Node VisitClassExpression(ClassExpression node)
    {
        var name = node.Id?.Name ?? CreateOwnerName(node.Body);
        var superClass = node.SuperClass;
        var result = LowerClass(ref superClass, node.Body, name);
        node.SuperClass = superClass;

        if (result.IsEmpty)
        {
            return node;
        }

        // The variables belong to a single evaluation of the expression, e.g. in a loop.
        var value = node.Id is null ? Named(_names.GetValueOrDefault(node), node) : node;
        var body = new List<Statement>();

        if (result.Variables.Count > 0)
        {
            body.Add(new VariableStatement(VariableKind.Let, result.Variables));
        }

        if (result.After.Count == 0)
        {
            body.Add(new ReturnStatement(value));
        }
        else
        {
            // The variable must not give its name to a class that does not have one.
            var isAnonymous = ReferenceEquals(value, node) && node.Id is null;
            body.Add(new VariableStatement(VariableKind.Const, [new VariableDeclarator(Id(name), isAnonymous ? new SequenceExpression([new NumericLiteral("0"), value]) : value)]));
            body.AddRange(result.After.Select(m => new ExpressionStatement(m)));
            body.Add(new ReturnStatement(Id(name)));
        }

        return Evaluate(body, [superClass, .. node.Body.Members.Select(GetComputedKey)], node);
    }

    private string CreateOwnerName(ClassBody body)
        => body.Members.Any(m => m is not MethodDefinition { Key: not PrivateIdentifier }) ? CreateName("class") : "";

    private static Expression? GetComputedKey(Node member) => member switch
    {
        MethodDefinition { Computed: true, Key: Expression key } => key,
        PropertyDefinition { Computed: true, Key: Expression key } => key,
        _ => null,
    };

    // -- the class -------------------------------------------------------------

    /// <summary>
    /// Lowers a class in place. At first its members are arranged differently, and only then
    /// visited, so that everything is already where it belongs to.
    /// </summary>
    /// <param name="name">Refers to the class from the outside.</param>
    private ClassResult LowerClass(ref Expression? superClass, ClassBody body, string name)
    {
        superClass = ExOpt(superClass);
        var result = new ClassResult();
        var privates = new Dictionary<string, PrivateName?>(StringComparer.Ordinal);
        var isLowered = Rearrange(body, superClass is not null, name, privates, result);

        _privates.Add(privates);
        _loweredClasses += isLowered ? 1 : 0;
        Ch(body);
        _loweredClasses -= isLowered ? 1 : 0;
        _privates.RemoveAt(_privates.Count - 1);
        return result;
    }

    private static bool IsStatic(Node member) => member switch
    {
        MethodDefinition method => method.Static,
        PropertyDefinition field => field.Static,
        _ => true,
    };

    private static PrivateIdentifier? GetPrivateKey(Node member) => member switch
    {
        MethodDefinition method => method.Key as PrivateIdentifier,
        PropertyDefinition field => field.Key as PrivateIdentifier,
        _ => null,
    };

    /// <summary>Returns true if the private members of the class were lowered.</summary>
    private bool Rearrange(ClassBody body, bool isDerived, string name, Dictionary<string, PrivateName?> privates, ClassResult result)
    {
        var (hasFields, hasStaticFields, hasBlocks, hasPrivateElement, hasStaticPrivateElement) = (false, false, false, false, false);

        foreach (var member in body.Members)
        {
            if (GetPrivateKey(member) is { } id)
            {
                privates[GetName(id)] = null;
                hasPrivateElement |= !IsStatic(member);
                hasStaticPrivateElement |= IsStatic(member);
            }

            hasFields |= member is PropertyDefinition { Static: false };
            hasStaticFields |= member is PropertyDefinition { Static: true };
            hasBlocks |= member is StaticBlock;
        }

        var lowersPrivates = privates.Count > 0 && (Lacks(SyntaxFeatures.PrivateMembers) || Lacks(SyntaxFeatures.PrivateIn) && PrivateInFinder.Contains(body));
        var lowersFields = Lacks(SyntaxFeatures.ClassFields) && hasFields || lowersPrivates && hasPrivateElement;

        if (!lowersPrivates && !lowersFields && !(Lacks(SyntaxFeatures.ClassFields) && hasStaticFields))
        {
            if (!hasBlocks || !Lacks(SyntaxFeatures.StaticBlocks))
            {
                return false;
            }

            if (!Lacks(SyntaxFeatures.ClassFields | SyntaxFeatures.PrivateMembers))
            {
                // The value of a field has access to the same things.
                for (var i = 0; i < body.Members.Count; i++)
                {
                    if (body.Members[i] is StaticBlock block)
                    {
                        body.Members[i] = At(new PropertyDefinition(new PrivateIdentifier($"#{CreateName("block")}"), Run(block), false, true, []), block);
                    }
                }

                return false;
            }
        }

        // They could need what is only there afterwards.
        var lowersStatics = hasStaticFields || hasBlocks || lowersPrivates && hasStaticPrivateElement;
        var classes = new ClassBuilder(this, body, isDerived, name, privates, result);
        classes.Build(lowersPrivates, lowersFields, lowersStatics);
        return lowersPrivates;
    }

    /// <summary>Turns a static block into an expression.</summary>
    private static CallExpression Run(StaticBlock block)
        => At(Call(new ParenthesizedExpression(new ArrowFunctionExpression([], At(new BlockStatement(block.Body), block), false))), block);

    private sealed class ClassBuilder(SyntaxLowering owner, ClassBody body, bool isDerived, string name, Dictionary<string, PrivateName?> privates, ClassResult result)
    {
        private readonly List<Node> _members = [];
        private readonly List<Node> _tail = [];
        private readonly List<Expression> _instance = [];
        private readonly List<Statement> _static = [];
        // Computed keys of fields that are gone, for the next member to evaluate.
        private readonly List<Expression> _keys = [];
        private MethodDefinition? _constructor;

        public void Build(bool lowersPrivates, bool lowersFields, bool lowersStatics)
        {
            if (lowersPrivates)
            {
                DeclarePrivates();
            }

            foreach (var member in body.Members)
            {
                switch (member)
                {
                    case MethodDefinition { MethodKind: MethodKind.Constructor, Static: false } constructor:
                        _constructor = constructor;
                        _members.Add(constructor);
                        break;
                    case MethodDefinition { Key: PrivateIdentifier id } method when lowersPrivates:
                        TakePrivate(method, privates[GetName(id)]!, GetName(id));
                        break;
                    case PropertyDefinition field when field.Static ? lowersStatics : lowersFields:
                        AddField(field);
                        break;
                    case StaticBlock block when lowersStatics:
                        _static.Add(VarCollectorFinds(block) ? At(new ExpressionStatement(Run(block)), block) : At(new BlockStatement(block.Body), block));
                        break;
                    case MethodDefinition method:
                        EvaluateKeys(method);
                        _members.Add(method);
                        break;
                    default:
                        _members.Add(member);
                        break;
                }
            }

            AddInstance();
            AddStatic();

            if (_keys.Count > 0)
            {
                EvaluateKeys((MethodDefinition)_tail[^1]);
            }

            _members.AddRange(_tail);
            body.Members = _members;
        }

        private static bool VarCollectorFinds(StaticBlock block)
        {
            var names = new List<string>();
            VarCollector.Collect(block.Body, names);
            return names.Count > 0;
        }

        private void DeclarePrivates()
        {
            // There is one mark for all methods of an object, and one for those of the class.
            string?[] marks = [null, null];

            foreach (var member in body.Members)
            {
                if (GetPrivateKey(member) is not { } id)
                {
                    continue;
                }

                var key = GetName(id);

                if (member is PropertyDefinition)
                {
                    var store = AddVariable(key, "WeakMap");
                    privates[key] = new PrivateName { Store = store, IsField = true };
                    continue;
                }

                ref var mark = ref marks[IsStatic(member) ? 1 : 0];

                if (mark is null)
                {
                    mark = AddVariable("methods", "WeakSet");
                    var expression = Call(owner.Use("mark"), new ThisExpression(), Id(mark));

                    if (IsStatic(member))
                    {
                        _static.Add(new ExpressionStatement(expression));
                    }
                    else
                    {
                        _instance.Add(expression);
                    }
                }

                privates[key] ??= new PrivateName { Store = mark };
            }
        }

        private string AddVariable(string key, string? type = null)
        {
            var variable = owner.CreateName(key);
            result.Variables.Add(new VariableDeclarator(Id(variable), type is null ? null : new NewExpression(Id(type), [])));
            return variable;
        }

        private void TakePrivate(MethodDefinition method, PrivateName target, string key)
        {
            var variable = Take(method.Value, key, method.Static, $"{(method.MethodKind switch { MethodKind.Get => "get ", MethodKind.Set => "set ", _ => "" })}#{key}", method);

            switch (method.MethodKind)
            {
                case MethodKind.Get: target.Getter = variable; break;
                case MethodKind.Set: target.Setter = variable; break;
                default: target.Method = variable; break;
            }
        }

        /// <summary>Adds a method to the class and moves it to a variable afterwards.</summary>
        private string Take(FunctionExpression function, string key, bool isStatic, string? functionName, Node origin)
        {
            var variable = AddVariable(key);
            var method = At(new MethodDefinition(Id(variable), function, MethodKind.Method, false, isStatic, []), origin);
            _tail.Add(method);
            var target = isStatic ? Id(name) : (Expression)Member(Id(name), "prototype");
            result.After.Add(Assign(Id(variable), functionName is null
                ? Call(owner.Use("take"), target, Text(variable))
                : Call(owner.Use("take"), target, Text(variable), Text(functionName))));
            return variable;
        }

        // The keys have to be evaluated together with those of all others, in their order. What
        // is left when the class ends is up to the last method.
        private void EvaluateKeys(MethodDefinition method)
        {
            if (_keys.Count == 0)
            {
                return;
            }

            var key = method switch
            {
                { Computed: true } => (Expression)method.Key,
                { Key: Identifier id } => Text(id.Name),
                { Key: StringLiteral or NumericLiteral } => (Expression)method.Key,
                _ => null,
            };

            if (key is not null)
            {
                method.Key = new SequenceExpression([.. _keys, key]);
                method.Computed = true;
                _keys.Clear();
            }
        }

        private void AddField(PropertyDefinition field)
        {
            Expression expression;

            if (field.Key is PrivateIdentifier id && privates[GetName(id)] is { } target)
            {
                expression = Call(owner.Use("add"), new ThisExpression(), Id(target.Store), Named(field, Text($"#{GetName(id)}"), field.Value) ?? Undefined());
            }
            else
            {
                Expression key;

                if (field.Key is Identifier constant && !field.Computed)
                {
                    key = Text(constant.Name);
                }
                else if (field.Key is StringLiteral or NumericLiteral)
                {
                    key = (Expression)field.Key;
                }
                else
                {
                    var variable = AddVariable("key");
                    _keys.Add(Assign(Id(variable), Call(owner.Use("getKey"), (Expression)field.Key)));
                    key = Id(variable);
                }

                expression = Named(field, key, field.Value) is { } value
                    ? Call(owner.Use("define"), new ThisExpression(), At(key, field.Key), value)
                    : Call(owner.Use("define"), new ThisExpression(), At(key, field.Key));
            }

            At(expression, field);

            if (field.Static)
            {
                _static.Add(At(new ExpressionStatement(expression), field));
            }
            else
            {
                _instance.Add(expression);
            }
        }

        // A function without a name gets the one of the field.
        private static Expression? Named(PropertyDefinition field, Expression key, Expression? value)
        {
            if (value is null || Unwrap(value) is not (ArrowFunctionExpression or FunctionExpression { Id: null } or ClassExpression { Id: null }))
            {
                return value;
            }

            return key switch
            {
                StringLiteral text => LoweringRewriter.Named(text.Value, value),
                NumericLiteral number => At(new MemberExpression(new ObjectExpression([new Property(new NumericLiteral(number.Raw), value, PropertyKind.Init, false, false, false)]), new NumericLiteral(number.Raw), true, false), field),
                Identifier id => At(new MemberExpression(new ObjectExpression([new Property(Id(id.Name), value, PropertyKind.Init, true, false, false)]), Id(id.Name), true, false), field),
                _ => value,
            };
        }

        private void AddStatic()
        {
            if (_static.Count > 0)
            {
                var variable = Take(new FunctionExpression(null, [], new BlockStatement(_static), false, false), "static", true, null, body);
                result.After.Add(Call(Member(Id(variable), "call"), Id(name)));
            }
        }

        private void AddInstance()
        {
            if (_instance.Count == 0)
            {
                return;
            }

            if (_constructor is null)
            {
                IList<Statement> statements = isDerived
                    ? [new ExpressionStatement(Call(new SuperExpression(), new SpreadElement(Id("arguments"))))]
                    : [];
                _constructor = At(new MethodDefinition(Id("constructor"), new FunctionExpression(null, [], new BlockStatement(statements), false, false), MethodKind.Constructor, false, false, []), body);
                _members.Insert(0, _constructor);
            }

            var target = _constructor.Value.Body.Body;
            var calls = isDerived ? SuperCallFinder.Find(_constructor.Value) : [];
            var index = 0;
            var canInline = true;

            if (isDerived)
            {
                index = target.TakeWhile(m => m is not ExpressionStatement { Expression: CallExpression { Callee: SuperExpression } }).Count() + 1;
                canInline = calls.Count == 1 && index <= target.Count;
            }

            // The remaining keys need a member that evaluates them.
            if (canInline && (_keys.Count == 0 || _static.Count > 0) && !HasConflict(_constructor.Value))
            {
                foreach (var expression in _instance)
                {
                    target.Insert(index++, At(new ExpressionStatement(expression), expression));
                }

                return;
            }

            List<Statement> statement = [.. _instance.Select(m => At(new ExpressionStatement(m), m)), new ReturnStatement(new ThisExpression())];
            var variable = Take(new FunctionExpression(null, [], new BlockStatement(statement), false, false), "init", false, null, body);

            if (!isDerived)
            {
                target.Insert(0, new ExpressionStatement(Call(Member(Id(variable), "call"), new ThisExpression())));
                return;
            }

            foreach (var call in calls)
            {
                // Its own node becomes the outer call, as it is known to whatever contains it.
                var inner = At(new CallExpression(call.Callee, call.Arguments, false), call);
                call.Callee = Member(Id(variable), "call");
                call.Arguments = [inner];
            }
        }

        // The constructor may have variables with the names that the fields refer to.
        private bool HasConflict(FunctionExpression constructor)
        {
            var names = new List<string>();

            foreach (var parameter in constructor.Parameters)
            {
                BindingNames.Collect(parameter.Pattern, names);
            }

            VarCollector.Collect(constructor.Body.Body, names);

            foreach (var statement in constructor.Body.Body)
            {
                if (statement is VariableStatement variable)
                {
                    foreach (var declarator in variable.Declarations)
                    {
                        BindingNames.Collect(declarator.Id, names);
                    }
                }
                else if (statement is FunctionDeclaration { Id: { } function })
                {
                    names.Add(function.Name);
                }
                else if (statement is ClassDeclaration { Id: { } cls })
                {
                    names.Add(cls.Name);
                }
            }

            return ReferenceFinder.Contains(_instance, names);
        }
    }

    // -- finders ---------------------------------------------------------------

    /// <summary>Finds the calls of <c>super</c> that belong to a constructor.</summary>
    private sealed class SuperCallFinder : AstRewriter
    {
        private readonly List<CallExpression> _calls = [];

        public static List<CallExpression> Find(FunctionExpression constructor)
        {
            var finder = new SuperCallFinder();
            finder.RewriteList(constructor.Parameters);
            finder.Visit(constructor.Body);
            return finder._calls;
        }

        protected override Node Dispatch(Node node)
        {
            if (node is CallExpression { Callee: SuperExpression } call)
            {
                _calls.Add(call);
            }

            // It can be in the head of a class, but not in the body of one.
            return node is FunctionExpression or FunctionDeclaration ? node : base.Dispatch(node);
        }
    }

    /// <summary>Looks for one of some names, or a <c>new.target</c>, which is not the same in a
    /// constructor. Names of properties count as well, which does no harm.</summary>
    private sealed class ReferenceFinder(HashSet<string> names) : AstRewriter
    {
        private bool _found;

        public static bool Contains(List<Expression> expressions, List<string> names)
        {
            var finder = new ReferenceFinder([.. names]);

            foreach (var expression in expressions)
            {
                finder.Visit(expression);
            }

            return finder._found;
        }

        protected override Node Dispatch(Node node)
        {
            _found |= node is Identifier id && names.Contains(id.Name) || node is MetaProperty { Meta: "new" };
            return _found ? node : base.Dispatch(node);
        }
    }

    /// <summary>Looks for <c>#x in obj</c>.</summary>
    private sealed class PrivateInFinder : AstRewriter
    {
        private bool _found;

        public static bool Contains(Node node)
        {
            var finder = new PrivateInFinder();
            finder.Visit(node);
            return finder._found;
        }

        protected override Node VisitBinaryExpression(BinaryExpression node)
        {
            var innermost = node;

            while (innermost.Left is BinaryExpression left)
            {
                innermost = left;
            }

            _found |= innermost.Left is PrivateIdentifier;
            return base.VisitBinaryExpression(node);
        }
    }
}
