namespace NetPack.Graph;

using NetPack.Graph.Bundles;
using NetPack.Syntax;
using NetPack.Syntax.Printer;
using Ast = NetPack.Syntax.Ast;

/// <summary>
/// Implements React Fast Refresh instrumentation (the equivalent of the
/// <c>react-refresh/babel</c> plugin, adapted to NetPack's module runtime).
///
/// For every module that declares React components, the module body is wrapped
/// so that each top-level component is registered with the Fast Refresh runtime
/// (<c>$RefreshReg$</c>). When a module exports only components it installs a
/// <c>module.hot.accept</c> boundary; on a hot update the module factory re-runs,
/// re-registers its (new) component functions under the same family id, and asks
/// the runtime to reconcile — preserving component state across edits.
///
/// State can only be preserved as long as a component uses the same hooks in the same
/// order. Therefore, components and custom hooks also get a signature, made from the
/// calls of hooks in them. Once it differs, the component is mounted anew.
///
/// The runtime itself is the official <c>react-refresh/runtime</c> package,
/// resolved from the project's <c>node_modules</c> and exposed through the
/// <c>globalThis.__netpackRefresh</c> shim built by <see cref="BuildSetup"/>.
/// </summary>
public static class ReactRefresh
{
    private const string RefreshVar = "$RefreshReg$";
    private const string Global = "globalThis.__netpackRefresh";

    /// <summary>
    /// Instruments a module factory body: registers each top-level component and
    /// installs a refresh boundary. Returns the body unchanged when the module
    /// declares no components. <paramref name="module"/> and <paramref name="exports"/>
    /// are what the parameters of the factory are called.
    /// </summary>
    public static List<Ast.Statement> Instrument(IReadOnlyList<Ast.Statement> body, int moduleId, string module = "module", string exports = "exports")
    {
        var hasComponents = body.Any(s => ComponentName(s) is not null);

        if (!hasComponents)
        {
            if (!body.Any(s => FindFunction(s) is { Name: { } name } && IsHookName(name)))
            {
                return body as List<Ast.Statement> ?? [.. body];
            }

            var signed = new List<Ast.Statement>(body.Count + 1);

            foreach (var statement in body)
            {
                signed.Add(statement);
                AddSignature(signed, statement);
            }

            return signed;
        }

        var result = new List<Ast.Statement>(body.Count + 4);

        // Factory-local $RefreshReg$ that attributes registrations to this module.
        result.AddRange(Parse(
            $"var {RefreshVar} = function (type, id) {{ {Global}.register(type, \"{moduleId} \" + id); }};"));

        foreach (var statement in body)
        {
            result.Add(statement);
            var name = ComponentName(statement);

            if (name is not null)
            {
                result.AddRange(Parse($"{RefreshVar}({name}, \"{name}\");"));
            }

            AddSignature(result, statement);
        }

        // Self-accepting boundary when every export is a component.
        result.AddRange(Parse(
            $"if ({module}.hot && {Global} && {Global}.isBoundary({exports})) {{ " +
            $"{module}.hot.accept(function () {{ {Global}.perform(); }}); }}"));

        return result;
    }

    /// <summary>
    /// Builds the one-time runtime setup: pulls in <c>react-refresh/runtime</c>
    /// (module id <paramref name="runtimeId"/>), injects it into the global hook
    /// and exposes the <c>__netpackRefresh</c> shim used by instrumented modules.
    /// Must run before any component module executes.
    /// </summary>
    public static List<Ast.Statement> BuildSetup(int runtimeId)
    {
        var js =
            "(function () {\n" +
            "  if (globalThis.__netpackRefresh) return;\n" +
            $"  var RR = {JsRuntime.Require}({runtimeId});\n" +
            "  if (!RR || !RR.injectIntoGlobalHook) return;\n" +
            "  RR.injectIntoGlobalHook(globalThis);\n" +
            "  var __t;\n" +
            "  globalThis.__netpackRefresh = {\n" +
            "    register: function (type, id) { RR.register(type, id); },\n" +
            "    sign: function (type, key, hooks) {\n" +
            // A hook that is not accessible from the outside has an unknown signature.
            "      if (type) RR.setSignature(type, key, false, function () { try { return hooks(); } catch (err) { return [null]; } });\n" +
            "    },\n" +
            "    perform: function () { clearTimeout(__t); __t = setTimeout(RR.performReactRefresh, 30); },\n" +
            "    isBoundary: function (exp) {\n" +
            "      if (exp == null || (typeof exp !== \"object\" && typeof exp !== \"function\")) return false;\n" +
            "      var all = true, any = false;\n" +
            "      for (var k in exp) { if (k === \"__esModule\") continue; any = true; if (!RR.isLikelyComponentType(exp[k])) all = false; }\n" +
            "      return any && all;\n" +
            "    }\n" +
            "  };\n" +
            "})();";

        return Parse(js);
    }

    private static void AddSignature(List<Ast.Statement> result, Ast.Statement statement)
    {
        if (FindFunction(statement) is { Name: { } name, Function: { } function })
        {
            var finder = new HookFinder();
            finder.Visit(function);

            if (finder.Key.Length > 0)
            {
                result.AddRange(Parse(
                    $"if ({Global}) {Global}.sign({name}, {CssModules.JsString(Hash.Short(finder.Key, 12))}, function () {{ return [{string.Join(", ", finder.CustomHooks)}]; }});"));
            }
        }
    }

    /// <summary>Gets the function that a component or a hook is declared with.</summary>
    private static (string? Name, Ast.Node? Function) FindFunction(Ast.Statement statement)
    {
        var (name, function) = statement switch
        {
            Ast.FunctionDeclaration f => (f.Id?.Name, (Ast.Node?)f),
            Ast.VariableStatement { Declarations: [{ Id: Ast.Identifier id, Init: { } init }] } => (id.Name, GetInnerFunction(init)),
            _ => (null, null),
        };

        return function is not null && (IsComponentName(name) || IsHookName(name)) ? (name, function) : default;
    }

    private static Ast.Expression? GetInnerFunction(Ast.Expression init) => StackGuard.IsLow ? StackGuard.Continue(GetInnerFunction, init) : init switch
    {
        Ast.ArrowFunctionExpression or Ast.FunctionExpression => init,
        // The runtime finds the signature of a wrapped function by the wrapper.
        Ast.CallExpression { Arguments: [Ast.Expression inner, ..] } when IsHocCall(init) => GetInnerFunction(inner),
        _ => null,
    };

    private static bool IsHookName(string? name)
        => name is { Length: > 3 } && name.StartsWith("use", StringComparison.Ordinal) && !char.IsLower(name[3]);

    /// <summary>Collects the calls of hooks that belong to a function itself.</summary>
    private sealed class HookFinder : Ast.AstRewriter
    {
        private static readonly HashSet<string> BuiltIn =
        [
            "useState", "useReducer", "useEffect", "useLayoutEffect", "useMemo", "useCallback", "useRef", "useContext",
            "useImperativeHandle", "useDebugValue", "useId", "useDeferredValue", "useTransition", "useInsertionEffect",
            "useSyncExternalStore", "useOptimistic", "useFormStatus", "useFormState", "useActionState", "useEffectEvent",
        ];

        private readonly System.Text.StringBuilder _key = new();
        private bool _entered;

        public string Key => _key.ToString();

        public List<string> CustomHooks { get; } = [];

        protected override Ast.Node Dispatch(Ast.Node node)
        {
            switch (node)
            {
                case Ast.FunctionDeclaration or Ast.FunctionExpression or Ast.ArrowFunctionExpression when _entered:
                case Ast.ClassDeclaration or Ast.ClassExpression:
                    return node;
                case Ast.FunctionDeclaration or Ast.FunctionExpression or Ast.ArrowFunctionExpression:
                    _entered = true;
                    break;
                case Ast.VariableDeclarator { Init: Ast.CallExpression call } declarator when GetHookName(call.Callee) is not null:
                    _key.Append(JsPrinter.Print(declarator.Id, PrinterOptions.Compact)).Append('=');
                    break;
                case Ast.CallExpression call when GetHookName(call.Callee) is { } name:
                    _key.Append(name);

                    if (BuiltIn.Contains(name))
                    {
                        // A different initial state is only visible if there is a new state.
                        var initial = name switch { "useState" => 0, "useReducer" => 1, _ => -1 };

                        if (initial >= 0 && call.Arguments.Count > initial)
                        {
                            _key.Append('(').Append(JsPrinter.Print(call.Arguments[initial], PrinterOptions.Compact)).Append(')');
                        }
                    }
                    else
                    {
                        CustomHooks.Add(JsPrinter.Print(call.Callee, PrinterOptions.Compact));
                    }

                    _key.Append(';');
                    break;
            }

            return base.Dispatch(node);
        }

        private static string? GetHookName(Ast.Expression callee) => StackGuard.IsLow ? StackGuard.Continue(GetHookName, callee) : callee switch
        {
            Ast.Identifier identifier when IsHookName(identifier.Name) => identifier.Name,
            Ast.MemberExpression { Property: Ast.Identifier property } when IsHookName(property.Name) => property.Name,
            // `(0, __i0.useStore)()`, a hook that was imported.
            Ast.SequenceExpression { Expressions: [_, var last] } => GetHookName(last),
            _ => null,
        };
    }

    private static List<Ast.Statement> Parse(string js)
        => [.. Parser.ParseModule(js, "netpack:react-refresh").Body];

    private static string? ComponentName(Ast.Statement statement) => statement switch
    {
        Ast.FunctionDeclaration f when IsComponentName(f.Id?.Name) => f.Id!.Name,
        Ast.ClassDeclaration c when IsComponentName(c.Id?.Name) => c.Id!.Name,
        Ast.VariableStatement v when v.Declarations.Count == 1 => ComponentDeclarator(v.Declarations[0]),
        _ => null,
    };

    private static string? ComponentDeclarator(Ast.VariableDeclarator declarator)
        => declarator.Id is Ast.Identifier id && IsComponentName(id.Name) && IsComponentInit(declarator.Init)
            ? id.Name
            : null;

    private static bool IsComponentInit(Ast.Expression? init)
        => init is Ast.ArrowFunctionExpression or Ast.FunctionExpression || IsHocCall(init);

    // `const X = memo(...)` / `const X = React.forwardRef(...)` and friends.
    private static bool IsHocCall(Ast.Expression? expression)
        => expression is Ast.CallExpression call && IsHocCallee(call.Callee);

    private static bool IsHocCallee(Ast.Expression callee) => callee switch
    {
        Ast.Identifier i => i.Name is "memo" or "forwardRef",
        Ast.MemberExpression m => m.Property is Ast.Identifier p && p.Name is "memo" or "forwardRef",
        _ => false,
    };

    // React's convention: a component's name starts with an uppercase letter.
    private static bool IsComponentName(string? name)
        => !string.IsNullOrEmpty(name) && char.IsUpper(name[0]);
}
