namespace NetPack.Graph;

using System.Collections.Generic;
using System.Linq;
using System.Text;
using NetPack.Syntax;
using NetPack.Syntax.Ast;

/// <summary>A single <c>&lt;style&gt;</c> block of a Vue SFC.</summary>
public sealed class VueStyleBlock
{
    /// <summary>The (already preprocessed and, when scoped, selector-rewritten) CSS text.</summary>
    public string Css { get; init; } = "";

    /// <summary>Whether this block carried the <c>scoped</c> attribute.</summary>
    public bool Scoped { get; init; }
}

/// <summary>
/// The extracted top-level blocks of a Vue single-file component. IO (reading the
/// file, resolving <c>src</c>, preprocessing <c>lang</c>) happens in the caller;
/// this record is a pure, already-resolved view of the SFC.
/// </summary>
public sealed class VueDescriptor
{
    /// <summary>The <c>&lt;template&gt;</c> markup used for runtime compilation when
    /// build-time precompilation is unavailable (no template, or an unsupported
    /// construct). Null when a precompiled <see cref="RenderBody"/> is present.</summary>
    public string? Template { get; init; }

    /// <summary>The precompiled render expression (the body of <c>render()</c>), or
    /// null when the template falls back to runtime compilation.</summary>
    public string? RenderBody { get; init; }

    /// <summary>Vue runtime helpers the render body references (canonical names).</summary>
    public IReadOnlyCollection<string> RenderHelpers { get; init; } = [];

    /// <summary>The tags of the components in the template.</summary>
    public IReadOnlyCollection<string> RenderComponents { get; init; } = [];

    /// <summary>The custom directives in the template, e.g. <c>focus</c> for <c>v-focus</c>.</summary>
    public IReadOnlyCollection<string> RenderDirectives { get; init; } = [];

    /// <summary>
    /// The module with the compiler for a <see cref="Template"/> that is left to the browser,
    /// as the usual build of Vue comes without it. If null it is up to the application to
    /// provide a build that has one, e.g. since Vue is an external.
    /// </summary>
    public string? RuntimeCompiler { get; init; }

    /// <summary>The names that occur in the template, or null if it is not known. An import in
    /// TypeScript that is not among them may be a type, i.e. must not be used as a value.</summary>
    public IReadOnlySet<string>? TemplateNames { get; init; }

    /// <summary>The names of the classes of each <c>&lt;style module&gt;</c>, by the name that
    /// the template has for it (<c>$style</c>).</summary>
    public IReadOnlyDictionary<string, Dictionary<string, string>> StyleModules { get; init; } = new Dictionary<string, Dictionary<string, string>>();

    /// <summary>The classic <c>&lt;script&gt;</c> block contents, or null when absent.</summary>
    public string? Script { get; init; }

    /// <summary>The <c>&lt;script setup&gt;</c> block contents, or null when absent.</summary>
    public string? ScriptSetup { get; init; }

    /// <summary>The <c>&lt;style&gt;</c> blocks, in source order.</summary>
    public IReadOnlyList<VueStyleBlock> Styles { get; init; } = [];

    /// <summary>Project-relative path, used for the scope id and the <c>__file</c> marker.</summary>
    public string RelativePath { get; init; } = "";

    /// <summary>The <c>data-v-*</c> scope id used for scoped styles.</summary>
    public string ScopeId { get; init; } = "";
}

/// <summary>
/// Turns the extracted blocks of a Vue single-file component into a virtual
/// JavaScript module, mirroring what <c>@vue/compiler-sfc</c> produces but staying
/// entirely native. A classic <c>&lt;script&gt;</c> default export becomes the
/// component; a <c>&lt;script setup&gt;</c> block is compiled into a
/// <c>setup()</c> function (imports hoisted, top-level bindings returned for the
/// template, and the macros such as <c>defineProps</c> expanded, see
/// <see cref="VueSetup"/>). The template is attached as a render function, or as a string
/// for Vue's runtime compiler, and scoped styles set <c>__scopeId</c>.
/// </summary>
public static class VueSfc
{
    /// <summary>The local the component object is bound to inside the generated module.</summary>
    public const string ComponentLocal = "__sfc_main";

    internal static readonly ParserOptions ScriptOptions = new() { Tolerant = true, TypeScript = true, Jsx = true };

    public static string Generate(VueDescriptor sfc) => Generate(sfc, []);

    /// <exception cref="VueSfcException">There is something that cannot be compiled.</exception>
    internal static string Generate(VueDescriptor sfc, ICollection<VueSfcException> warnings)
    {
        var setup = string.IsNullOrWhiteSpace(sfc.ScriptSetup) ? null : new VueSetup(sfc);
        setup?.Warnings.ForEach(warnings.Add);
        var sb = new StringBuilder();

        // Scoped styles are stamped onto the precompiled render's vnodes via
        // pushScopeId/popScopeId (in addition to the component's __scopeId).
        var scopedRender = sfc.RenderBody is not null
            && sfc.Styles.Any(s => s.Scoped)
            && !string.IsNullOrEmpty(sfc.ScopeId);

        // 0) Import the Vue runtime helpers that the generated code needs.
        var helpers = new SortedSet<string>(setup?.Helpers ?? [], System.StringComparer.Ordinal);

        if (sfc.RenderBody is not null)
        {
            helpers.UnionWith(sfc.RenderHelpers);

            if (scopedRender)
            {
                helpers.Add("pushScopeId");
                helpers.Add("popScopeId");
            }
        }

        if (helpers.Count > 0)
        {
            var specifiers = string.Join(", ", helpers.Select(h => $"{h} as _vue_{h}"));
            sb.Append("import { ").Append(specifiers).Append(" } from \"vue\";\n");
        }

        if (sfc is { RenderBody: null, Template: not null, RuntimeCompiler: { } compiler })
        {
            sb.Append("import { compile as _vue_compile } from ").Append(CssModules.JsString(compiler)).Append(";\n");
        }

        // 1) Build the component object bound to __sfc_main from the script block(s).
        if (setup is not null)
        {
            sb.Append(setup.Component);
        }
        else
        {
            sb.Append(BuildScript(sfc.Script)).Append(";\n");
        }

        // 2) Inject the (already preprocessed / scoped) CSS of every <style> block.
        var css = string.Concat(sfc.Styles.Select(s => s.Css));

        if (css.Length > 0)
        {
            sb.Append("(function () {\n");
            sb.Append("  const __css = ").Append(CssModules.JsString(css)).Append(";\n");
            sb.Append("  if (typeof document !== \"undefined\") {\n");
            sb.Append("    const __el = document.createElement(\"style\");\n");
            sb.Append("    __el.textContent = __css;\n");
            sb.Append("    document.head.appendChild(__el);\n");
            sb.Append("  }\n");
            sb.Append("})();\n");
        }

        // 3) Scoped styles: tag the component so the runtime stamps the scope id
        //    onto the elements it renders.
        if (sfc.Styles.Any(s => s.Scoped) && !string.IsNullOrEmpty(sfc.ScopeId))
        {
            sb.Append(ComponentLocal).Append(".__scopeId = ").Append(CssModules.JsString(sfc.ScopeId)).Append(";\n");
        }

        // What the names of the classes in a <style module> are. Vue looks here for `$style`.
        if (sfc.StyleModules.Count > 0)
        {
            static string Print<T>(IEnumerable<KeyValuePair<string, T>> entries, System.Func<T, string> print)
                => $"{{ {string.Join(", ", entries.Select(m => $"{CssModules.JsString(m.Key)}: {print(m.Value)}"))} }}";

            sb.Append(ComponentLocal).Append(".__cssModules = ").Append(Print(sfc.StyleModules, m => Print(m, CssModules.JsString))).Append(";\n");
        }

        // 4) Attach the render function. A precompiled render is preferred; otherwise
        //    the raw template string is left for Vue's runtime compiler.
        if (sfc.RenderBody is { } body)
        {
            sb.Append(BuildRenderFunction(body, sfc, setup, scopedRender ? sfc.ScopeId : null));
        }
        else if (sfc.Template is { } template)
        {
            var text = CssModules.JsString(template);
            sb.Append(ComponentLocal).Append(sfc.RuntimeCompiler is null ? $".template = {text}" : $".render = _vue_compile({text})").Append(";\n");
        }

        sb.Append(ComponentLocal).Append(".__file = ").Append(CssModules.JsString(sfc.RelativePath)).Append(";\n");
        sb.Append("export default ").Append(ComponentLocal).Append(";\n");
        return sb.ToString();
    }

    /// <summary>Emits <c>__sfc_main.render = function (_ctx, _cache) { … }</c>, with a
    /// <c>resolveComponent</c> lookup hoisted for each component tag the body uses, and the
    /// same for directives. Those that only exist within <c>setup</c> are taken from there.
    /// When <paramref name="scopeId"/> is set (scoped styles), the render body is
    /// wrapped in <c>pushScopeId</c>/<c>popScopeId</c> so the created vnodes carry
    /// the <c>data-v-*</c> attribute.</summary>
    private static string BuildRenderFunction(string body, VueDescriptor sfc, VueSetup? setup, string? scopeId)
    {
        var sb = new StringBuilder();
        sb.Append(ComponentLocal).Append(".render = function (_ctx, _cache) {\n");

        foreach (var tag in sfc.RenderComponents)
        {
            var name = VueTemplateCompiler.PascalName(tag);
            sb.Append("  const _component_").Append(VueTemplateCompiler.Sanitize(tag)).Append(" = ")
              .Append(setup?.IsLocal(name) == true ? $"_ctx.{name}" : $"_vue_resolveComponent({CssModules.JsString(tag)})").Append(";\n");
        }

        foreach (var directive in sfc.RenderDirectives)
        {
            var name = VueTemplateCompiler.DirectiveLocal(directive);
            sb.Append("  const _directive_").Append(VueTemplateCompiler.Sanitize(directive)).Append(" = ")
              .Append(setup?.IsBound(name) == true ? $"_ctx.{name}" : $"_vue_resolveDirective({CssModules.JsString(directive)})").Append(";\n");
        }

        if (scopeId is not null)
        {
            sb.Append("  _vue_pushScopeId(").Append(CssModules.JsString(scopeId)).Append(");\n");
            sb.Append("  const _node = ").Append(body).Append(";\n");
            sb.Append("  _vue_popScopeId();\n");
            sb.Append("  return _node;\n};\n");
        }
        else
        {
            sb.Append("  return ").Append(body).Append(";\n};\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Rebinds a classic script's <c>export default &lt;expr&gt;</c> to
    /// <c>const __sfc_main = &lt;expr&gt;</c> so the rest of the module can decorate
    /// it, while preserving every other statement verbatim.
    /// </summary>
    private static string BuildScript(string? script)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            return $"const {ComponentLocal} = {{}}";
        }

        var module = Parser.ParseModule(script, "sfc-script.js", ScriptOptions);
        var def = module.Body.OfType<ExportDefaultDeclaration>().FirstOrDefault();

        if (def is null)
        {
            return $"{script}\nconst {ComponentLocal} = {{}}";
        }

        var head = script[..def.Start];
        var declaration = script[def.Declaration.Start..];
        return $"{head}const {ComponentLocal} = {declaration}";
    }
}
