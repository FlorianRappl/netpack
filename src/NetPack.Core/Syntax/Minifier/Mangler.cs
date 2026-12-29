namespace NetPack.Syntax.Minifier;

using System.Collections.Generic;
using System.Threading.Tasks;
using NetPack.Syntax.Ast;

/// <summary>
/// A scope-aware identifier minifier ("mangler"). It shortens the names of
/// local bindings — function parameters, and <c>var</c>/<c>let</c>/<c>const</c>/
/// function/class declarations inside function or block scopes — while leaving
/// module-level bindings, globals, property names, and the import/export
/// interface untouched.
///
/// Safety model: every generated name is <b>globally unique</b> and avoids every
/// identifier that already appears anywhere in the program. Because each binding
/// gets its own fresh name and every reference is rewritten to its binding's
/// name, there is no possibility of accidental capture or collision — at the
/// cost of not reusing names across sibling scopes (a future optimization).
///
/// In a NetPack bundle each module's body is wrapped in an arrow function, so a
/// module's top-level declarations are function-scoped and therefore do get
/// mangled (and as modules cannot see each other's variables, this can be found out for
/// many of them at once); only the small runtime shell (<c>addModule</c>, <c>require</c>, the
/// module cache, and the ESM import/export surface) stays at module scope and is
/// preserved.
/// </summary>
public sealed class Mangler
{
    private sealed class Binding
    {
        public required string Original;
        public string? NewName;
        public bool CanRename = true;
    }

    private sealed class Scope
    {
        public Scope? Parent;
        public bool IsFunction;
        public bool IsModule;

        // Created on first use: most scopes (plain blocks) declare nothing.
        public Dictionary<string, Binding>? Decls;
    }

    private readonly record struct Reference(Identifier Node, Scope Scope);
    private readonly record struct Occurrence(Identifier Node, Binding Binding);
    private readonly record struct Shorthand(Property Property, Identifier Value, string Original);

    private readonly List<Reference> _references = new();
    private readonly List<Shorthand> _shorthands = new();
    private readonly HashSet<string> _allNames = new(System.StringComparer.Ordinal);

    // In the order of the program. What was found by a part is in between.
    private readonly List<List<Binding>> _bindings = [[]];

    // Everything that has to be renamed along with its binding. These are kept in one list
    // as most bindings only have a few, which would make for a lot of tiny lists.
    private readonly List<List<Occurrence>> _occurrences = [[]];

    private Scope _scope;
    private Scope _fnScope;

    public Mangler()
        => _scope = _fnScope = new Scope { IsFunction = true, IsModule = true };

    // Takes care of a part of what is found in the given scopes, which it does not modify.
    private Mangler(Scope scope, Scope fnScope)
    {
        _scope = scope;
        _fnScope = fnScope;
    }

    public void Process(SourceFile file)
    {
        foreach (var statement in file.Body.Each())
        {
            AnalyzeStatement(statement);
        }
        Resolve(null);
        AssignNames();
        Apply();
    }

    /// <summary>
    /// Analyzes the modules of a bundle. Everything they declare is only visible within the
    /// factory, so what remains to be resolved afterwards are references to the outside.
    /// </summary>
    private void AnalyzeModules(ObjectExpression registry)
    {
        var (scope, fnScope) = (_scope, _fnScope);
        var ranges = WorkRanges.Split(registry.Properties, ModuleRegistry.GetWeight);
        var parts = WorkRanges.Run(ranges, range =>
        {
            var part = new Mangler(scope, fnScope);

            for (var i = range.Start.Value; i < range.End.Value; i++)
            {
                part.AnalyzeObjectMember(registry.Properties[i]);
            }

            part.Resolve(scope);
            return part;
        });

        foreach (var part in parts)
        {
            _bindings.AddRange(part._bindings);
            _occurrences.AddRange(part._occurrences);
            _references.AddRange(part._references);
            _shorthands.AddRange(part._shorthands);
            _allNames.UnionWith(part._allNames);
        }

        _bindings.Add([]);
    }

    // -- name bookkeeping --------------------------------------------------

    // Only a few of the names could ever be generated, the others do not need to be known.
    private void AddName(string name)
    {
        if (NameGenerator.CanCreate(name))
        {
            _allNames.Add(name);
        }
    }

    private Binding? Declare(Scope target, string name, Identifier node, bool canRename = true)
    {
        AddName(name);

        // Module-scope bindings are never renamed and need no binding record;
        // recording their name (above) is enough to keep generated names clear.
        if (target.IsModule)
        {
            return null;
        }

        // Every module factory declares at least module/exports/require, so start with
        // room for a few more names rather than growing right away.
        var decls = target.Decls ??= new(6, System.StringComparer.Ordinal);

        if (!decls.TryGetValue(name, out var binding))
        {
            binding = new Binding { Original = name, CanRename = canRename };
            decls[name] = binding;
            _bindings[^1].Add(binding);
        }
        else if (!canRename)
        {
            binding.CanRename = false;
        }

        _occurrences[0].Add(new Occurrence(node, binding));
        return binding;
    }

    private void Use(Identifier node)
    {
        AddName(node.Name);
        _references.Add(new Reference(node, _scope));
    }

    // -- scope helpers -----------------------------------------------------

    private void EnterFunction(IList<Parameter> parameters, Node? body, Identifier? selfName)
    {
        var prevScope = _scope;
        var prevFn = _fnScope;

        if (selfName is not null)
        {
            EnterOwnName(selfName);
        }

        var fn = new Scope { Parent = _scope, IsFunction = true };
        _scope = fn;
        _fnScope = fn;

        foreach (var parameter in parameters.Each())
        {
            DeclarePattern(parameter.Pattern, isVar: true);
            if (parameter.Initializer is not null)
            {
                AnalyzeExpression(parameter.Initializer);
            }
        }

        if (body is BlockStatement block)
        {
            foreach (var statement in block.Body.Each())
            {
                AnalyzeStatement(statement);
            }
        }
        else if (body is Expression expression)
        {
            AnalyzeExpression(expression);
        }

        _scope = prevScope;
        _fnScope = prevFn;
    }

    /// <summary>
    /// Declares the name of a function or class expression, which is only visible inside of it.
    /// There it hides whatever has the same name outside. It is kept, as somebody may look at
    /// the <c>name</c> of the function or class.
    /// </summary>
    private void EnterOwnName(Identifier name)
    {
        _scope = new Scope { Parent = _scope, IsFunction = false };
        Declare(_scope, name.Name, name, canRename: false);
    }

    private void EnterBlock(IList<Statement> body)
    {
        var prev = _scope;
        _scope = new Scope { Parent = prev, IsFunction = false };
        foreach (var statement in body.Each())
        {
            AnalyzeStatement(statement);
        }
        _scope = prev;
    }

    // -- declarations ------------------------------------------------------

    private void DeclarePattern(Node pattern, bool isVar)
    {
        if (StackGuard.IsLow)
        {
            StackGuard.Continue(static m => m.self.DeclarePattern(m.pattern, m.isVar), (self: this, pattern, isVar));
            return;
        }

        switch (pattern)
        {
            case Identifier id:
                Declare(isVar ? _fnScope : _scope, id.Name, id);
                break;
            case ObjectExpression obj:
                foreach (var member in obj.Properties.Each())
                {
                    if (member is SpreadElement spread)
                    {
                        DeclarePattern(spread.Argument, isVar);
                    }
                    else if (member is Property property)
                    {
                        if (property.Computed && property.Key is Expression computedKey)
                        {
                            AnalyzeExpression(computedKey);
                        }

                        if (IsSimpleShorthand(property, out var shorthandId))
                        {
                            var binding = Declare(isVar ? _fnScope : _scope, shorthandId.Name, shorthandId);
                            if (binding is not null)
                            {
                                _shorthands.Add(new Shorthand(property, shorthandId, shorthandId.Name));
                            }
                        }
                        else if (property.Shorthand && property.Key is Identifier keyId)
                        {
                            // `{ x = default }` binding pattern: keep the name to
                            // avoid a lossy expansion, but still shadow correctly.
                            Declare(isVar ? _fnScope : _scope, keyId.Name, keyId, canRename: false);
                            if (property.Value is Expression def && !ReferenceEquals(def, property.Key))
                            {
                                AnalyzeExpression(def);
                            }
                        }
                        else if (property.Value is not null)
                        {
                            DeclarePattern(property.Value, isVar);
                        }
                    }
                }
                break;
            case ArrayExpression arr:
                foreach (var element in arr.Elements.Each())
                {
                    if (element is null)
                    {
                        continue;
                    }
                    if (element is SpreadElement spread)
                    {
                        DeclarePattern(spread.Argument, isVar);
                    }
                    else
                    {
                        DeclarePattern(element, isVar);
                    }
                }
                break;
            case AssignmentExpression assign:
                DeclarePattern(assign.Left, isVar);
                AnalyzeExpression(assign.Right);
                break;
            default:
                // e.g. `for (obj.prop in xs)` — an assignment target, not a binding.
                if (pattern is Expression expression)
                {
                    AnalyzeExpression(expression);
                }
                break;
        }
    }

    private static bool IsSimpleShorthand(Property property, out Identifier id)
    {
        if (property.Shorthand && property.Value is Identifier value && ReferenceEquals(property.Value, property.Key))
        {
            id = value;
            return true;
        }
        id = null!;
        return false;
    }

    // -- statements --------------------------------------------------------

    private void AnalyzeStatementOnNewStack(Statement? statement) => StackGuard.Continue(() => AnalyzeStatement(statement));

    private void AnalyzeExpressionOnNewStack(Expression? expression) => StackGuard.Continue(() => AnalyzeExpression(expression));

    private void AnalyzeStatement(Statement? statement)
    {
        if (StackGuard.IsLow)
        {
            AnalyzeStatementOnNewStack(statement);
            return;
        }

        switch (statement)
        {
            case null:
            case EmptyStatement:
            case DebuggerStatement:
            case TypeOnlyDeclaration:
                break;
            case BlockStatement block:
                EnterBlock(block.Body);
                break;
            case VariableStatement variable:
                AnalyzeVariableStatement(variable);
                break;
            case FunctionDeclaration func:
                if (func.Id is not null)
                {
                    Declare(_scope, func.Id.Name, func.Id);
                }
                EnterFunction(func.Parameters, func.Body, null);
                break;
            case ClassDeclaration cls:
                AnalyzeClass(cls.Id, cls.SuperClass, cls.Body, cls.Decorators, declareName: true);
                break;
            case ExpressionStatement expr:
                AnalyzeExpression(expr.Expression);
                break;
            case ReturnStatement ret:
                if (ret.Argument is not null) AnalyzeExpression(ret.Argument);
                break;
            case IfStatement ifs:
                AnalyzeExpression(ifs.Test);
                AnalyzeStatement(ifs.Consequent);
                AnalyzeStatement(ifs.Alternate);
                break;
            case WhileStatement whi:
                AnalyzeExpression(whi.Test);
                AnalyzeStatement(whi.Body);
                break;
            case DoWhileStatement dow:
                AnalyzeStatement(dow.Body);
                AnalyzeExpression(dow.Test);
                break;
            case ForStatement fors:
                AnalyzeForHead(fors);
                break;
            case ForInStatement forin:
                AnalyzeForInOf(forin.Left, forin.Right, forin.Body);
                break;
            case ForOfStatement forof:
                AnalyzeForInOf(forof.Left, forof.Right, forof.Body);
                break;
            case ThrowStatement thr:
                AnalyzeExpression(thr.Argument);
                break;
            case TryStatement trys:
                AnalyzeStatement(trys.Block);
                if (trys.Handler is not null)
                {
                    var prev = _scope;
                    _scope = new Scope { Parent = prev, IsFunction = false };
                    if (trys.Handler.Param is not null) DeclarePattern(trys.Handler.Param, isVar: false);
                    foreach (var s in trys.Handler.Body.Body.Each()) AnalyzeStatement(s);
                    _scope = prev;
                }
                if (trys.Finalizer is not null) AnalyzeStatement(trys.Finalizer);
                break;
            case SwitchStatement sw:
                AnalyzeExpression(sw.Discriminant);
                var prevScope = _scope;
                _scope = new Scope { Parent = prevScope, IsFunction = false };
                foreach (var c in sw.Cases.Each())
                {
                    if (c.Test is not null) AnalyzeExpression(c.Test);
                    foreach (var s in c.Body.Each()) AnalyzeStatement(s);
                }
                _scope = prevScope;
                break;
            case LabeledStatement lab:
                AnalyzeStatement(lab.Body);
                break;
            case ImportDeclaration import:
                foreach (var spec in import.Specifiers.Each()) AddName(spec.Local.Name);
                break;
            case ExportNamedDeclaration en:
                if (en.Declaration is not null) AnalyzeStatement(en.Declaration);
                foreach (var spec in en.Specifiers.Each())
                {
                    if (spec.Local is Identifier li) AddName(li.Name);
                }
                break;
            case ExportDefaultDeclaration ed:
                if (ed.Declaration is Statement ds) AnalyzeStatement(ds);
                else if (ed.Declaration is Expression de) AnalyzeExpression(de);
                break;
            case ExportAllDeclaration:
                break;
            default:
                break;
        }
    }

    private void AnalyzeVariableStatement(VariableStatement variable)
    {
        var isVar = variable.DeclarationKind == VariableKind.Var;
        foreach (var declarator in variable.Declarations.Each())
        {
            DeclarePattern(declarator.Id, isVar);
            if (declarator.Init is not null)
            {
                AnalyzeExpression(declarator.Init);
            }
        }
    }

    private void AnalyzeForHead(ForStatement fors)
    {
        var prev = _scope;
        _scope = new Scope { Parent = prev, IsFunction = false };
        if (fors.Init is VariableStatement vs) AnalyzeVariableStatement(vs);
        else if (fors.Init is Expression e) AnalyzeExpression(e);
        if (fors.Test is not null) AnalyzeExpression(fors.Test);
        if (fors.Update is not null) AnalyzeExpression(fors.Update);
        AnalyzeStatement(fors.Body);
        _scope = prev;
    }

    private void AnalyzeForInOf(Node left, Expression right, Statement body)
    {
        var prev = _scope;
        _scope = new Scope { Parent = prev, IsFunction = false };
        if (left is VariableStatement vs) AnalyzeVariableStatement(vs);
        else if (left is Expression e) AnalyzeExpression(e);
        AnalyzeExpression(right);
        AnalyzeStatement(body);
        _scope = prev;
    }

    private void AnalyzeClass(Identifier? id, Expression? superClass, ClassBody body, IList<Decorator> decorators, bool declareName)
    {
        var prevScope = _scope;

        foreach (var decorator in decorators.Each()) AnalyzeExpression(decorator.Expression);

        if (id is not null)
        {
            if (declareName) Declare(_scope, id.Name, id);
            else EnterOwnName(id);
        }
        if (superClass is not null) AnalyzeExpression(superClass);

        foreach (var member in body.Members.Each())
        {
            switch (member)
            {
                case MethodDefinition m:
                    foreach (var d in m.Decorators.Each()) AnalyzeExpression(d.Expression);
                    if (m.Computed && m.Key is Expression mk) AnalyzeExpression(mk);
                    else AddKeyName(m.Key);
                    EnterFunction(m.Value.Parameters, m.Value.Body, null);
                    break;
                case PropertyDefinition f:
                    foreach (var d in f.Decorators.Each()) AnalyzeExpression(d.Expression);
                    if (f.Computed && f.Key is Expression fk) AnalyzeExpression(fk);
                    else AddKeyName(f.Key);
                    if (f.Value is not null) AnalyzeExpression(f.Value);
                    break;
                case StaticBlock sb:
                    EnterFunctionBody(sb.Body);
                    break;
            }
        }

        if (!declareName) _scope = prevScope;
    }

    private void EnterFunctionBody(IList<Statement> statements)
    {
        var prevScope = _scope;
        var prevFn = _fnScope;
        var fn = new Scope { Parent = prevScope, IsFunction = true };
        _scope = fn;
        _fnScope = fn;
        foreach (var s in statements.Each()) AnalyzeStatement(s);
        _scope = prevScope;
        _fnScope = prevFn;
    }

    // -- expressions -------------------------------------------------------

    private void AnalyzeExpression(Expression? expression)
    {
        if (StackGuard.IsLow)
        {
            AnalyzeExpressionOnNewStack(expression);
            return;
        }

        switch (expression)
        {
            case null:
            case NumericLiteral:
            case BigIntLiteral:
            case StringLiteral:
            case BooleanLiteral:
            case NullLiteral:
            case RegExpLiteral:
            case ThisExpression:
            case SuperExpression:
            case PrivateIdentifier:
            case MetaProperty:
            case Raw:
                break;
            case Identifier id:
                Use(id);
                break;
            case TemplateLiteral tpl:
                foreach (var e in tpl.Expressions.Each()) AnalyzeExpression(e);
                break;
            case TaggedTemplateExpression tag:
                AnalyzeExpression(tag.Tag);
                foreach (var e in tag.Quasi.Expressions.Each()) AnalyzeExpression(e);
                break;
            case ArrayExpression arr:
                foreach (var el in arr.Elements.Each()) if (el is not null) AnalyzeExpression(el);
                break;
            case ObjectExpression obj:
                AnalyzeObjectExpression(obj);
                break;
            case SpreadElement spread:
                AnalyzeExpression(spread.Argument);
                break;
            case ParenthesizedExpression paren:
                AnalyzeExpression(paren.Expression);
                break;
            case MemberExpression member:
                AnalyzeExpression(member.Object);
                if (member.Computed && member.Property is Expression prop) AnalyzeExpression(prop);
                else AddKeyName(member.Property);
                break;
            case CallExpression call:
                AnalyzeExpression(call.Callee);
                foreach (var a in call.Arguments.Each()) AnalyzeExpression(a);
                break;
            case NewExpression neww:
                AnalyzeExpression(neww.Callee);
                foreach (var a in neww.Arguments.Each()) AnalyzeExpression(a);
                break;
            case ImportExpression imp:
                AnalyzeExpression(imp.Source);
                if (imp.Options is not null) AnalyzeExpression(imp.Options);
                break;
            case UnaryExpression un:
                AnalyzeExpression(un.Argument);
                break;
            case UpdateExpression up:
                AnalyzeExpression(up.Argument);
                break;
            case AwaitExpression aw:
                AnalyzeExpression(aw.Argument);
                break;
            case YieldExpression yi:
                if (yi.Argument is not null) AnalyzeExpression(yi.Argument);
                break;
            case BinaryExpression bin:
                AnalyzeExpression(bin.Left);
                AnalyzeExpression(bin.Right);
                break;
            case LogicalExpression log:
                AnalyzeExpression(log.Left);
                AnalyzeExpression(log.Right);
                break;
            case AssignmentExpression asg:
                AnalyzeExpression(asg.Left);
                AnalyzeExpression(asg.Right);
                break;
            case ConditionalExpression cond:
                AnalyzeExpression(cond.Test);
                AnalyzeExpression(cond.Consequent);
                AnalyzeExpression(cond.Alternate);
                break;
            case SequenceExpression seq:
                foreach (var e in seq.Expressions.Each()) AnalyzeExpression(e);
                break;
            case FunctionExpression fn:
                EnterFunction(fn.Parameters, fn.Body, fn.Id);
                break;
            case ArrowFunctionExpression arrow:
                EnterFunction(arrow.Parameters, arrow.Body, null);
                break;
            case ClassExpression ce:
                AnalyzeClass(ce.Id, ce.SuperClass, ce.Body, System.Array.Empty<Decorator>(), declareName: false);
                break;
            case JsxElement jsx:
                AnalyzeJsxElement(jsx);
                break;
            case JsxFragment frag:
                foreach (var c in frag.Children.Each()) AnalyzeJsxChild(c);
                break;
            default:
                break;
        }
    }

    private void AnalyzeObjectExpression(ObjectExpression obj)
    {
        if (ModuleRegistry.Is(obj))
        {
            AnalyzeModules(obj);
            return;
        }

        foreach (var member in obj.Properties.Each())
        {
            AnalyzeObjectMember(member);
        }
    }

    private void AnalyzeObjectMember(Node member)
    {
        if (member is SpreadElement spread)
        {
            AnalyzeExpression(spread.Argument);
            return;
        }
        if (member is not Property property)
        {
            return;
        }

        if (property.Computed && property.Key is Expression computedKey)
        {
            AnalyzeExpression(computedKey);
        }
        else
        {
            AddKeyName(property.Key);
        }

        if (property.Method && property.Value is FunctionExpression method)
        {
            EnterFunction(method.Parameters, method.Body, null);
        }
        else if (IsSimpleShorthand(property, out var shorthandId))
        {
            Use(shorthandId);
            _shorthands.Add(new Shorthand(property, shorthandId, shorthandId.Name));
        }
        else if (property.Value is Expression value)
        {
            AnalyzeExpression(value);
        }
    }

    private void AddKeyName(Node key)
    {
        switch (key)
        {
            case Identifier id: AddName(id.Name); break;
            case PrivateIdentifier pid: AddName(pid.Name); break;
        }
    }

    private void AnalyzeJsxElement(JsxElement jsx)
    {
        foreach (var attribute in jsx.OpeningElement.Attributes.Each())
        {
            if (attribute is JsxSpreadAttribute spread) AnalyzeExpression(spread.Argument);
            else if (attribute is JsxAttribute { Value: JsxExpressionContainer { Expression: { } e } }) AnalyzeExpression(e);
        }
        foreach (var child in jsx.Children.Each()) AnalyzeJsxChild(child);
    }

    private void AnalyzeJsxChild(Node child)
    {
        if (child is JsxExpressionContainer { Expression: { } e }) AnalyzeExpression(e);
        // Not directly, as the check for the remaining stack is in there.
        else if (child is JsxElement or JsxFragment) AnalyzeExpression((Expression)child);
    }

    // -- resolution + renaming --------------------------------------------

    /// <summary>
    /// Finds the binding of each reference. A part stops at <paramref name="outer"/>, the
    /// scope it shares with others: more might be declared there later on. So it is left
    /// with the references that nobody but its owner can resolve.
    /// </summary>
    private void Resolve(Scope? outer)
    {
        var open = 0;

        // What is left is moved to the front, i.e. the list changes on the way.
        for (var i = 0; i < _references.Count; i++)
        {
            var reference = _references[i];
            var scope = reference.Scope;
            while (scope is not null && scope != outer)
            {
                if (scope.Decls is { } decls && decls.TryGetValue(reference.Node.Name, out var binding))
                {
                    _occurrences[0].Add(new Occurrence(reference.Node, binding));
                    break;
                }
                scope = scope.Parent;
            }

            // Module-scope bindings are not recorded, so there is nothing to find.
            if (scope is not null && scope == outer && !outer.IsModule)
            {
                _references[open++] = new Reference(reference.Node, outer);
            }
            // Unresolved => free/global; left untouched.
        }

        _references.RemoveRange(open, _references.Count - open);
    }

    private void AssignNames()
    {
        var generator = new NameGenerator(_allNames);
        foreach (var bindings in _bindings)
        {
            foreach (var binding in bindings)
            {
                if (binding.CanRename)
                {
                    binding.NewName = generator.Next();
                }
            }
        }
    }

    private void Apply()
    {
        // Every identifier belongs to a single binding.
        Parallel.ForEach(_occurrences, Rename);

        // Expand `{ x }` to `{ x: <new> }`, so the key keeps the original name while
        // the value has picked up the mangled one. Generated names never equal an
        // existing one, so a changed name is what tells that the value was renamed.
        foreach (var shorthand in _shorthands)
        {
            if (shorthand.Value.Name != shorthand.Original)
            {
                shorthand.Property.Shorthand = false;
                shorthand.Property.Key = new Identifier(shorthand.Original)
                {
                    Start = shorthand.Value.Start,
                    End = shorthand.Value.End,
                };
            }
        }
    }

    private static void Rename(List<Occurrence> occurrences)
    {
        foreach (var (node, binding) in occurrences)
        {
            if (binding.NewName is { } name)
            {
                node.Name = name;
            }
        }
    }

    // -- helpers -----------------------------------------------------------

    private sealed class NameGenerator
    {
        // 26 * 36^6 exceeds int.MaxValue, so eight characters always suffice.
        private const int MaxLength = 8;
        private const string First = "abcdefghijklmnopqrstuvwxyz";
        private const string Rest = "abcdefghijklmnopqrstuvwxyz0123456789";
        private static readonly HashSet<string> Reserved = new(System.StringComparer.Ordinal)
        {
            "do", "if", "in", "for", "let", "new", "try", "var", "case", "else", "enum",
            "eval", "null", "this", "true", "void", "with", "await", "break", "catch",
            "class", "const", "false", "super", "throw", "while", "yield", "delete",
            "export", "import", "public", "return", "static", "switch", "typeof",
            "default", "extends", "finally", "package", "private", "continue", "debugger",
            "function", "arguments", "interface", "protected", "implements", "instanceof",
        };

        private readonly HashSet<string> _taken;
        private int _counter;

        public NameGenerator(HashSet<string> taken) => _taken = taken;

        public string Next()
        {
            while (true)
            {
                var name = Encode(_counter++);
                if (!Reserved.Contains(name) && !_taken.Contains(name))
                {
                    return name;
                }
            }
        }

        /// <summary>Tells whether the name looks like a generated one.</summary>
        public static bool CanCreate(string name)
        {
            if (name.Length is 0 or > MaxLength || !char.IsAsciiLetterLower(name[0]))
            {
                return false;
            }

            foreach (var c in name)
            {
                if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c))
                {
                    return false;
                }
            }

            return true;
        }

        private static string Encode(int n)
        {
            System.Span<char> name = stackalloc char[MaxLength];
            var length = 0;
            name[length++] = First[n % 26];
            n /= 26;
            while (n > 0)
            {
                n--;
                name[length++] = Rest[n % 36];
                n /= 36;
            }
            return new string(name[..length]);
        }
    }
}
