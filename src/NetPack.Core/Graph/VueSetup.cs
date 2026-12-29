namespace NetPack.Graph;

using System.Collections.Generic;
using System.Linq;
using System.Text;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
// `Node` is ambiguous in this namespace (NetPack.Graph.Node vs the AST node).
using AstNode = NetPack.Syntax.Ast.Node;

/// <summary>
/// Compiles a <c>&lt;script setup&gt;</c> block (plus an optional classic
/// <c>&lt;script&gt;</c>) into <c>const __sfc_main = { … , setup() { … } };</c>. The code is
/// kept as it is, apart from the imports, which move to the top of the module, and the macros.
/// These do not exist at runtime. They describe the component, and are replaced by what they
/// evaluate to.
/// </summary>
internal sealed class VueSetup
{
    private static readonly HashSet<string> Macros =
        ["defineProps", "withDefaults", "defineEmits", "defineModel", "defineSlots", "defineExpose", "defineOptions"];

    private readonly record struct Edit(int Start, int End, string Text);

    private readonly VueDescriptor _sfc;
    private readonly string _source;
    private readonly VueTypes _types = new();
    private readonly List<string> _imports = [];
    private readonly List<string> _bindings = []; // top-level names exposed to the template
    private readonly HashSet<string> _seen = [];
    private readonly HashSet<string> _imported = [];
    private readonly List<Edit> _edits = [];
    private readonly HashSet<CallExpression> _expanded = [];
    private readonly HashSet<string> _helpers = [];
    // What is declared by defineModel.
    private readonly List<string> _modelProps = [];
    private readonly List<string> _modelEvents = [];
    private string? _props;
    private string? _emits;
    private string? _options;
    private bool _usesMergeDefaults;

    /// <exception cref="VueSfcException">There is something that cannot be compiled.</exception>
    public VueSetup(VueDescriptor sfc)
    {
        _sfc = sfc;
        _source = sfc.ScriptSetup!;
        var module = Parser.ParseModule(_source, "sfc-setup.js", VueSfc.ScriptOptions);
        _types.Add(_source, module);

        if (!string.IsNullOrWhiteSpace(sfc.Script))
        {
            _types.Add(sfc.Script, Parser.ParseModule(sfc.Script, "sfc-classic.js", VueSfc.ScriptOptions));
        }

        foreach (var statement in module.Body)
        {
            Process(statement);
        }

        new LeftoverFinder(this).Visit(module);
        Component = Build();
    }

    /// <summary>The code that declares the component.</summary>
    public string Component { get; }

    /// <summary>What works, but probably not as expected.</summary>
    public List<VueSfcException> Warnings { get; } = [];

    /// <summary>What the code needs from Vue. The names are prefixed with <c>_vue_</c>.</summary>
    public IReadOnlyCollection<string> Helpers => _helpers;

    /// <summary>Whether the template can get something by that name from <c>setup</c>.</summary>
    public bool IsBound(string name) => _seen.Contains(name);

    /// <summary>Whether something only exists within <c>setup</c>, in contrast to an import.</summary>
    public bool IsLocal(string name) => IsBound(name) && !_imported.Contains(name);

    private string Use(string helper)
    {
        _helpers.Add(helper);
        return "_vue_" + helper;
    }

    private VueSfcException Fail(AstNode node, string message) => new(message, _source, node.Start);

    // -- the statements ----------------------------------------------------

    private void AddBinding(string name)
    {
        if (!string.IsNullOrEmpty(name) && _seen.Add(name))
        {
            _bindings.Add(name);
        }
    }

    private void Process(Statement statement)
    {
        switch (statement)
        {
            case ImportDeclaration import:
                _edits.Add(new(import.Start, import.End, ""));

                if (!import.TypeOnly)
                {
                    _imports.Add(_source[import.Start..import.End]);

                    foreach (var specifier in import.Specifiers.Where(m => m is not ImportSpecifier { TypeOnly: true }))
                    {
                        _imported.Add(specifier.Local.Name);

                        if (_sfc.TemplateNames?.Contains(specifier.Local.Name) != false)
                        {
                            AddBinding(specifier.Local.Name);
                        }
                    }
                }
                break;

            case VariableStatement variable:
                foreach (var declarator in variable.Declarations)
                {
                    var names = new List<string>();
                    BindingNames.Collect(declarator.Id, names);
                    names.ForEach(AddBinding);
                    Expand(declarator.Init);

                    if (declarator is { Id: ObjectExpression, Init: CallExpression { Callee: Identifier { Name: "defineProps" or "withDefaults" } } })
                    {
                        Warnings.Add(Fail(declarator.Id, "Props that are destructured keep their first value. Assign them to a variable instead, e.g. `const props = defineProps(…)`."));
                    }
                }
                break;

            case FunctionDeclaration { Id: { } id }:
                AddBinding(id.Name);
                break;

            case ClassDeclaration { Id: { } id }:
                AddBinding(id.Name);
                break;

            case ExpressionStatement { Expression: CallExpression { Callee: Identifier { Name: "defineOptions" } } call }:
                _options = GetArgument(call, 0);
                _expanded.Add(call);
                _edits.Add(new(statement.Start, statement.End, ""));
                break;

            case ExpressionStatement { Expression: var expression }:
                Expand(expression);
                break;
        }
    }

    // -- the macros --------------------------------------------------------

    /// <summary>Replaces a macro by what it evaluates to, and remembers what it declares.</summary>
    private void Expand(Expression? expression)
    {
        if (expression is not CallExpression { Callee: Identifier { Name: var name } } call || !Macros.Contains(name))
        {
            return;
        }

        switch (name)
        {
            case "defineProps" or "withDefaults" when _props is not null:
            case "defineEmits" when _emits is not null:
                throw Fail(call, $"There must not be another call of {name}.");

            case "defineProps":
                _props = GetProps(call);
                Replace(call, "__props");
                break;

            case "withDefaults" when call.Arguments is [CallExpression { Callee: Identifier { Name: "defineProps" } } inner, ..]:
                _props = $"__mergeDefaults({GetProps(inner)}, {GetArgument(call, 1) ?? "{}"})";
                _usesMergeDefaults = true;
                _expanded.Add(inner);
                Replace(call, "__props");
                break;

            case "defineEmits":
                _emits = GetEmits(call);
                Replace(call, "__ctx.emit");
                break;

            case "defineModel":
                Replace(call, GetModel(call));
                break;

            case "defineSlots":
                Replace(call, "__ctx.slots");
                break;

            case "defineExpose":
                // Without an argument there is nothing to see from the outside.
                _expanded.Add(call);
                _edits.Add(call.Arguments.Count == 0
                    ? new(call.Start, call.End, "__ctx.expose()")
                    : new(call.Callee.Start, call.Callee.End, "__ctx.expose"));
                break;
        }
    }

    private void Replace(CallExpression call, string text)
    {
        _expanded.Add(call);
        _edits.Add(new(call.Start, call.End, text));
    }

    /// <summary>Gets the type argument, which excludes an ordinary one.</summary>
    private VueType? GetTypeArgument(CallExpression call)
    {
        var type = VueTypes.GetArguments(_source, call).FirstOrDefault();

        if (type is not null && call.Arguments.Count > 0)
        {
            throw Fail(call, $"{((Identifier)call.Callee).Name} accepts either a type or an argument, but not both.");
        }

        return type;
    }

    private string GetProps(CallExpression call)
    {
        if (GetTypeArgument(call) is not { } type)
        {
            return GetArgument(call, 0) ?? "{}";
        }

        var props = _types.GetProps(type);
        return props.Count == 0 ? "{}" : $"{{ {string.Join(", ", props.Select(m => $"{CssModules.JsString(m.Key)}: {m.Value.Declaration}"))} }}";
    }

    private string GetEmits(CallExpression call)
        => GetTypeArgument(call) is { } type
            ? $"[{string.Join(", ", _types.GetEvents(type).Select(CssModules.JsString))}]"
            : GetArgument(call, 0) ?? "[]";

    /// <summary>
    /// Declares the prop and the event of <c>defineModel&lt;T&gt;(name?, options?)</c>. The
    /// options are partly those of the prop. The others, <c>get</c> and <c>set</c>, may make
    /// use of something in <c>setup</c> and therefore stay there.
    /// </summary>
    private string GetModel(CallExpression call)
    {
        var name = "modelValue";
        var options = call.Arguments.FirstOrDefault();

        if (options is StringLiteral literal)
        {
            name = literal.Value;
            options = call.Arguments.ElementAtOrDefault(1);
        }
        else if (options is not (null or ObjectExpression) || call.Arguments.Count > 1)
        {
            throw Fail(call, "The name of a model has to be a string literal.");
        }

        var modifiers = name == "modelValue" ? "modelModifiers" : $"{name}Modifiers";
        var declaration = new List<string>();
        var transforms = new List<string>();

        if (VueTypes.GetArguments(_source, call).FirstOrDefault() is { } type)
        {
            declaration.Add(_types.GetProp([type], true).TypeDeclaration);
        }

        switch (options)
        {
            case ObjectExpression obj:
                foreach (var member in obj.Properties)
                {
                    var isTransform = member is Property { Computed: false, Key: Identifier { Name: "get" or "set" } or StringLiteral { Value: "get" or "set" } };
                    (isTransform ? transforms : declaration).Add(_source[member.Start..member.End]);
                }
                break;
            case not null:
                throw Fail(options, "The options of a model have to be an object literal.");
        }

        var key = CssModules.JsString(name);

        if (_modelProps.Any(m => m.StartsWith($"{key}:", System.StringComparison.Ordinal)))
        {
            throw Fail(call, $"There are several models with the name {key}.");
        }

        _modelProps.Add($"{key}: {{ {string.Join(", ", declaration)} }}");
        _modelProps.Add($"{CssModules.JsString(modifiers)}: {{}}");
        _modelEvents.Add(CssModules.JsString($"update:{name}"));
        var transform = transforms.Count > 0 ? $", {{ {string.Join(", ", transforms)} }}" : "";
        return $"{Use("useModel")}(__props, {key}{transform})";
    }

    private string? GetArgument(CallExpression call, int index)
        => index < call.Arguments.Count ? _source[call.Arguments[index].Start..call.Arguments[index].End] : null;

    /// <summary>Finds the macros in places where they are not expanded. They would be missing at
    /// runtime, and so would what they declare.</summary>
    private sealed class LeftoverFinder(VueSetup setup) : AstRewriter
    {
        protected override AstNode Dispatch(AstNode node)
        {
            if (node is CallExpression { Callee: Identifier { Name: var name } } call && Macros.Contains(name) && !setup._expanded.Contains(call) && !setup.IsLocal(name))
            {
                throw setup.Fail(call, name == "withDefaults"
                    ? "withDefaults needs a call of defineProps as its first argument."
                    : $"{name} can only be used as a statement, or as the value of a variable, at the top level of <script setup>.");
            }

            return base.Dispatch(node);
        }
    }

    // -- the component -----------------------------------------------------

    private string Build()
    {
        var sb = new StringBuilder();

        foreach (var import in _imports)
        {
            sb.Append(import).Append('\n');
        }

        if (_usesMergeDefaults)
        {
            sb.Append(MergeDefaultsHelper);
        }

        sb.Append(BuildClassicBase(out var hasBase));

        var components = _sfc.RenderComponents.Select(VueTemplateCompiler.PascalName).Where(IsBound).Distinct().ToList();
        var registered = components.Where(_imported.Contains).ToList();

        sb.Append("const ").Append(VueSfc.ComponentLocal).Append(" = {\n");

        void Add(string? text)
        {
            if (text is not null)
            {
                sb.Append("  ").Append(text).Append(",\n");
            }
        }

        Add(hasBase ? $"...{BaseLocal}" : null);
        Add(_options is null ? null : $"...({_options})");
        // Register imported components the template uses so `resolveComponent`
        // finds them (script-setup bindings are otherwise invisible to it).
        Add(registered.Count > 0 ? $"components: {{ {string.Join(", ", registered)} }}" : null);
        Add(Merge("props", _props, _modelProps, "{ ", " }"));
        Add(Merge("emits", _emits, _modelEvents, "[", "]"));

        sb.Append("  setup(__props, __ctx) {\n");
        sb.Append(ApplyEdits()).Append('\n');

        if (_sfc.RenderBody is null)
        {
            // The compiler in the browser does not know about the bindings.
            AppendRegistration(sb, "components", components.Where(IsLocal).Select(m => (m, m)));
            AppendRegistration(sb, "directives", _sfc.RenderDirectives.Select(m => (m, VueTemplateCompiler.DirectiveLocal(m))).Where(m => IsBound(m.Item2)));
        }

        sb.Append("    return { ").Append(string.Join(", ", _bindings)).Append(" };\n");
        sb.Append("  }\n");
        sb.Append("};\n");
        return sb.ToString();
    }

    private static void AppendRegistration(StringBuilder sb, string option, IEnumerable<(string Name, string Local)> entries)
    {
        var text = string.Join(", ", entries.Select(m => $"{CssModules.JsString(m.Name)}: {m.Local}"));

        if (text.Length > 0)
        {
            var target = $"{VueSfc.ComponentLocal}.{option}";
            sb.Append("    ").Append(target).Append(" = { ...").Append(target).Append(", ").Append(text).Append(" };\n");
        }
    }

    // Both may be an array or an object, unless they were made here.
    private string? Merge(string option, string? declared, List<string> models, string open, string close)
    {
        var added = models.Count > 0 ? $"{open}{string.Join(", ", models)}{close}" : null;

        return (declared, added) switch
        {
            (null, null) => null,
            (not null, not null) => $"{option}: {Use("mergeModels")}({declared}, {added})",
            _ => $"{option}: {declared ?? added}",
        };
    }

    private const string BaseLocal = "__sfc_base";

    /// <summary>Hoists a classic script's statements and captures its default export
    /// as a base options local that the setup component spreads over.</summary>
    private string BuildClassicBase(out bool hasBase)
    {
        var classic = _sfc.Script;
        hasBase = !string.IsNullOrWhiteSpace(classic);

        if (!hasBase)
        {
            return "";
        }

        var module = Parser.ParseModule(classic!, "sfc-classic.js", VueSfc.ScriptOptions);
        var def = module.Body.OfType<ExportDefaultDeclaration>().FirstOrDefault();

        if (def is null)
        {
            return $"{classic}\nconst {BaseLocal} = {{}};\n";
        }

        var head = classic![..def.Start];
        var tail = classic[def.End..];
        var expr = classic[def.Declaration.Start..def.Declaration.End];
        return $"{head}const {BaseLocal} = {expr};{tail}\n";
    }

    private string ApplyEdits()
    {
        var sb = new StringBuilder(_source.Length);
        var cursor = 0;

        foreach (var edit in _edits.OrderBy(e => e.Start))
        {
            if (edit.Start < cursor)
            {
                continue; // skip overlapping edits defensively
            }

            sb.Append(_source, cursor, edit.Start - cursor);
            sb.Append(edit.Text);
            cursor = edit.End;
        }

        sb.Append(_source, cursor, _source.Length - cursor);
        return sb.ToString();
    }

    private const string MergeDefaultsHelper =
        "function __mergeDefaults(raw, defaults) {\n" +
        "  const props = Array.isArray(raw) ? raw.reduce((n, p) => (n[p] = {}, n), {}) : Object.assign({}, raw);\n" +
        "  for (const key in defaults) {\n" +
        "    const val = props[key];\n" +
        "    if (val && typeof val === \"object\" && !Array.isArray(val)) val.default = defaults[key];\n" +
        "    else props[key] = { type: val, default: defaults[key] };\n" +
        "  }\n" +
        "  return props;\n" +
        "}\n";
}
