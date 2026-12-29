namespace NetPack.Graph.Astro;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using NetPack.Syntax;
using NetPack.Syntax.Ast;

/// <summary>A <c>&lt;style></c> of an <c>.astro</c> file.</summary>
internal sealed record AstroStyle(string Content, string? Language, bool IsGlobal);

/// <summary>
/// A component of another framework that is needed in the browser (<c>client:load</c> etc.).
/// It is known by its import, as the module that takes care of it has to import it, too.
/// </summary>
internal sealed record AstroIsland(string Specifier, string ExportName, string LocalName, bool IsClientOnly);

/// <summary>What is wrong with an <c>.astro</c> file or not supported.</summary>
internal sealed record AstroWarning(string Message, int Offset);

/// <summary>
/// How the compiler hands over what is not a part of the generated module. Each function
/// provides the URL, as a placeholder that is replaced once the location is known.
/// </summary>
internal sealed record AstroHost(Func<string, string> AddScript, Func<AstroIsland, (string Url, string Key)> AddIsland)
{
    /// <summary>Whether to reduce the white space between the elements.</summary>
    public bool IsCompressing { get; init; }
}

/// <summary>The outcome of <see cref="AstroSfc"/>.</summary>
internal sealed record AstroModule(string Code, IReadOnlyList<AstroStyle> Styles, IReadOnlyList<AstroWarning> Warnings);

/// <summary>
/// Compiles an <c>.astro</c> component into a virtual JavaScript module. The file consists
/// of the frontmatter, i.e. a script between two <c>---</c>, and a template. The imports and
/// exports of the frontmatter stay at the top level of the module, where netpack resolves them
/// as ordinary dependencies. Everything else runs each time the component is rendered:
///
/// <code>
/// import { $$component, $$html, $$render } from "netpack:astro";
/// import Layout from "./Layout.astro";
///
/// const $$Component = $$component(async ($$result, Astro, props, slots) => {
///   {
///     const title = "Hello";
///     return $$html`${$$render($$result, "Layout", Layout, { "title": (title) }, {
///       "default": async () => $$html`&lt;h1>${title}&lt;/h1>`,
///     })}`;
///   }
/// });
/// export default $$Component;
/// </code>
///
/// The function that is exported is the same for each use: a complete site
/// (<see cref="AstroSite"/>) renders its pages with it, and a script that imports the
/// component calls it like any other function, <c>await render(props, slots)</c>. Only
/// a site knows what to do with scripts and islands, see <see cref="AstroHost"/>.
/// </summary>
internal sealed partial class AstroSfc
{
    /// <summary>The module with the functions that the generated code calls.</summary>
    public const string Runtime = "netpack:astro";

    /// <summary>The variable with the styles of a component that is not part of a site. They
    /// have to be compiled first, so it is up to the caller to add it to the module.</summary>
    public const string InlineStyles = "$$css";

    private static readonly ParserOptions FrontmatterOptions = new() { Tolerant = true, TypeScript = true };

    // There is nothing to see of these, so they do not need the attribute for the styles.
    private static readonly HashSet<string> UnstyledElements =
    [
        "base", "head", "link", "meta", "noscript", "script", "style", "slot", "title", "template", "html",
    ];

    [GeneratedRegex(@"\bAstro\s*\.\s*glob\s*(?:<[^()]*>\s*)?\(")]
    private static partial Regex Glob();

    [GeneratedRegex(@"[ \t\r\n\f]{2,}")]
    private static partial Regex WhiteSpace();

    private readonly string _source;
    private readonly string _fileName;
    private readonly AstroHost? _host;
    private readonly List<AstroStyle> _styles = [];
    private readonly List<AstroWarning> _warnings = [];
    private readonly List<string> _styleVariables = [];
    private readonly HashSet<string> _helpers = ["$$component", "$$html"];
    // The local name -> the module and the name of the export.
    private readonly Dictionary<string, (string Specifier, string Name)> _imports = [];
    // Components of which only the browser needs the code.
    private readonly HashSet<string> _clientOnly = [];
    private readonly HashSet<string> _serverUsed = [];
    private readonly string _scope;
    private bool _isScoped;
    private int _preformatted;

    private AstroSfc(string source, string fileName, string relativePath, AstroHost? host)
    {
        _source = source;
        _fileName = fileName;
        _host = host;
        _scope = $"data-astro-cid-{Hash.Short(relativePath)}";
    }

    /// <summary>
    /// Compiles the full text of an <c>.astro</c> file. The styles depend on the path relative
    /// to the project, so that every machine produces the same.
    /// </summary>
    /// <exception cref="AstroException">The file is not valid.</exception>
    public static AstroModule Compile(string source, string fileName, string relativePath, AstroHost? host = null)
        => new AstroSfc(source, fileName, relativePath, host).Compile();

    /// <summary>The selector for the elements of the component.</summary>
    public static string GetScope(string relativePath) => $"[data-astro-cid-{Hash.Short(relativePath)}]";

    private AstroModule Compile()
    {
        var (frontmatter, start) = SplitSections();
        var nodes = AstroParser.Parse(_source, start);
        var (imports, exports, body) = ReadFrontmatter(frontmatter);
        FindStyles(nodes);

        var template = new StringBuilder();
        EmitNodes(nodes, template, isRoot: true);

        var sb = new StringBuilder();
        sb.Append(body);

        if (_styleVariables.Count > 0)
        {
            sb.Append("const $$vars = ").Append(Use("$$styleVars")).Append("([").AppendJoin(", ", _styleVariables).Append("]);\n");
        }

        sb.Append("return $$html`").Append(template).Append("`;\n");
        var content = sb.ToString();
        sb.Clear();

        sb.Append("import { ").AppendJoin(", ", _helpers.Order(StringComparer.Ordinal)).Append(" } from \"").Append(Runtime).Append("\";\n");

        foreach (var import in imports)
        {
            AppendImport(sb, import, frontmatter);
        }

        foreach (var export in exports)
        {
            sb.Append(export).Append('\n');
        }

        // The block makes it possible that the frontmatter has variables with the names of
        // the parameters, e.g. `const { props } = Astro`.
        sb.Append("const $$Component = $$component(async ($$result, Astro, props, slots) => {\n{\n")
            .Append(_styles.Count > 0 && _host is null ? $"$$result.styles.add({InlineStyles});\n" : "")
            .Append(content)
            .Append("}\n}, ").Append(CssModules.JsString(Path.GetFileName(_fileName))).Append(");\n")
            .Append("export default $$Component;\n");
        return new AstroModule(sb.ToString(), _styles, _warnings);
    }

    private string Use(string helper)
    {
        _helpers.Add(helper);
        return helper;
    }

    private void Warn(string message, int offset) => _warnings.Add(new AstroWarning(message, offset));

    // -- frontmatter ---------------------------------------------------------------

    /// <summary>
    /// Splits the file at the pair of <c>---</c>. Without it, there is only a template. Provides
    /// the position at which that starts.
    /// </summary>
    private (string Frontmatter, int TemplateStart) SplitSections()
    {
        var open = 0;

        while (open < _source.Length && (char.IsWhiteSpace(_source[open]) || _source[open] == '\uFEFF'))
        {
            open++;
        }

        if (string.CompareOrdinal(_source, open, "---", 0, 3) != 0)
        {
            return ("", open);
        }

        // The text may follow right away, or there may be none at all.
        var close = _source.IndexOf("\n---", open + 3, StringComparison.Ordinal);

        if (close < 0)
        {
            throw new AstroException("The closing `---` of the frontmatter is missing.", open);
        }

        // What is in between is not a part of the page.
        var start = close + 4;

        while (start < _source.Length && char.IsWhiteSpace(_source[start]))
        {
            start++;
        }

        return (_source[(open + 3)..(close + 1)], start);
    }

    /// <summary>
    /// Separates imports and exports, which can only be at the top level, from the rest. The
    /// text stays the same, apart from <c>Astro.glob</c>: the files have to be known by now.
    /// </summary>
    private (List<ImportDeclaration> Imports, List<string> Exports, string Body) ReadFrontmatter(string frontmatter)
    {
        var imports = new List<ImportDeclaration>();
        var exports = new List<string>();
        var body = new StringBuilder();

        if (string.IsNullOrWhiteSpace(frontmatter))
        {
            return (imports, exports, "");
        }

        var module = Parser.ParseModule(frontmatter, _fileName, FrontmatterOptions);

        foreach (var statement in module.Body)
        {
            var text = frontmatter[statement.Start..statement.End];

            switch (statement)
            {
                case EmptyStatement or TypeOnlyDeclaration or ImportDeclaration { TypeOnly: true }:
                    break;

                case ImportDeclaration import:
                    imports.Add(import);

                    foreach (var specifier in import.Specifiers)
                    {
                        _imports[specifier.Local.Name] = (import.Source.Value, specifier switch
                        {
                            ImportSpecifier { Imported: Identifier name } => name.Name,
                            ImportSpecifier { Imported: StringLiteral name } => name.Value,
                            ImportNamespaceSpecifier => "*",
                            _ => "default",
                        });
                    }

                    break;

                case ExportNamedDeclaration or ExportDefaultDeclaration or ExportAllDeclaration:
                    exports.Add(ReplaceGlob(text));
                    break;

                default:
                    body.Append(ReplaceGlob(text)).Append('\n');
                    break;
            }
        }

        return (imports, exports, body.ToString());
    }

    private string ReplaceGlob(string code)
    {
        for (var match = Glob().Match(code); match.Success; match = Glob().Match(code, match.Index + 1))
        {
            var start = match.Index + match.Length;
            var end = AstroParser.FindEnd(code, start);
            code = $"{code[..match.Index]}{Use("$$glob")}(import.meta.glob({code[start..(end - 1)]}, {{ eager: true }})){code[end..]}";
        }

        return code;
    }

    /// <summary>Writes an import without the components that only the browser needs. They may
    /// not even work on the server.</summary>
    private void AppendImport(StringBuilder sb, ImportDeclaration import, string frontmatter)
    {
        var text = frontmatter[import.Start..import.End];
        var removed = import.Specifiers.Where(m => _clientOnly.Contains(m.Local.Name) && !IsUsed(m.Local.Name)).ToList();

        if (removed.Count == 0)
        {
            sb.Append(text).Append('\n');
            return;
        }

        var names = import.Specifiers.Except(removed).ToList();

        if (names.Count == 0)
        {
            return;
        }

        var parts = names.Where(m => m is not ImportSpecifier).Select(m => frontmatter[m.Start..m.End]).ToList();
        var named = names.OfType<ImportSpecifier>().Select(m => frontmatter[m.Start..m.End]).ToList();

        if (named.Count > 0)
        {
            parts.Add($"{{ {string.Join(", ", named)} }}");
        }

        sb.Append("import ").AppendJoin(", ", parts).Append(" from ").Append(CssModules.JsString(import.Source.Value)).Append(";\n");

        // A tag that is rendered, or any mention in the code of the frontmatter.
        bool IsUsed(string name) => _serverUsed.Contains(name)
            || Regex.Count(frontmatter, $@"(?<![\w$]){Regex.Escape(name)}(?![\w$])") > Regex.Count(text, $@"(?<![\w$]){Regex.Escape(name)}(?![\w$])");
    }

    // -- template ------------------------------------------------------------------

    /// <summary>
    /// Takes the styles out of the template. This comes first, as they decide whether the
    /// elements need an attribute.
    /// </summary>
    private void FindStyles(IReadOnlyList<AstroNode> nodes)
    {
        if (StackGuard.IsLow)
        {
            StackGuard.Continue(static m => m.Item1.FindStyles(m.nodes), (this, nodes));
            return;
        }

        foreach (var node in nodes)
        {
            if (node is AstroExpression expression)
            {
                foreach (var part in expression.Parts)
                {
                    FindStyles(part.Markup);
                }
            }
            else if (node is AstroElement element)
            {
                if (IsExtractedStyle(element))
                {
                    AddStyle(element);
                }
                else
                {
                    FindStyles(element.Children);
                }
            }
        }
    }

    private static bool IsExtractedStyle(AstroElement element)
        => element.Name == "style" && element.Find("is:inline") is null && element.Find("set:html") is null;

    private void AddStyle(AstroElement element)
    {
        var isGlobal = element.Find("is:global") is not null;

        foreach (var attribute in element.Attributes)
        {
            switch (attribute.Name)
            {
                case "define:vars":
                    _styleVariables.Add($"({ToText(attribute.Value)})");
                    break;
                case "lang" or "is:global" or "type":
                    break;
                default:
                    Warn($"The attribute '{attribute.Name}' of a <style> is ignored, as the styles become part of a stylesheet. Use `is:inline` to keep the element as it is.", attribute.Start);
                    break;
            }
        }

        _isScoped |= !isGlobal;
        _styles.Add(new AstroStyle(string.Concat(element.Children.OfType<AstroText>().Select(m => m.Value)), element.Find("lang")?.Text, isGlobal));
    }

    /// <summary>Writes nodes as the text of a template literal. Those at the root do not have
    /// an element around them that belongs to the component.</summary>
    private void EmitNodes(IReadOnlyList<AstroNode> nodes, StringBuilder sb, bool isRoot)
    {
        if (StackGuard.IsLow)
        {
            StackGuard.Continue(static m => m.Item1.EmitNodes(m.nodes, m.sb, m.isRoot), (this, nodes, sb, isRoot));
            return;
        }

        foreach (var node in nodes)
        {
            switch (node)
            {
                case AstroText text:
                    AppendText(sb, _host is { IsCompressing: true } && _preformatted == 0 ? Compress(text.Value) : text.Value);
                    break;
                case AstroExpression expression:
                    sb.Append("${");
                    EmitCode(expression.Parts, sb, isRoot);
                    sb.Append('}');
                    break;
                case AstroElement element:
                    EmitElement(element, sb, isRoot);
                    break;
            }
        }
    }

    /// <summary>Leaves a single character of each white space, which is all that one can
    /// see of it.</summary>
    private static string Compress(string text)
        => WhiteSpace().Replace(text, m => m.ValueSpan.Contains('\n') ? "\n" : " ");

    private void EmitCode(IReadOnlyList<AstroCode> parts, StringBuilder sb, bool isRoot)
    {
        foreach (var part in parts)
        {
            if (part.Text is not null)
            {
                sb.Append(part.Text);
            }
            else
            {
                sb.Append("$$html`");
                EmitNodes(part.Markup, sb, isRoot);
                sb.Append('`');
            }
        }
    }

    private string ToText(IReadOnlyList<AstroCode> parts)
    {
        var sb = new StringBuilder();
        EmitCode(parts, sb, isRoot: true);
        return sb.ToString().Trim();
    }

    private string ToText(AstroAttribute attribute) => attribute.Kind switch
    {
        AstroAttributeKind.Empty => "true",
        AstroAttributeKind.Text => CssModules.JsString(WebUtility.HtmlDecode(attribute.Text)),
        _ => $"({ToText(attribute.Value)})",
    };

    private void EmitElement(AstroElement element, StringBuilder sb, bool isRoot)
    {
        if (element.IsFragment)
        {
            EmitContent(element, sb, isRoot);
        }
        else if (element.IsComponent)
        {
            EmitComponent(element, sb);
        }
        else if (element.Name == "slot" && element.Find("is:inline") is null)
        {
            EmitSlot(element, sb, isRoot);
        }
        else if (element.Name == "script" && IsProcessedScript(element))
        {
            EmitScript(element, sb);
        }
        else if (!IsExtractedStyle(element))
        {
            EmitHostElement(element, sb, isRoot);
        }
    }

    private void EmitContent(AstroElement element, StringBuilder sb, bool isRoot)
    {
        if (element.Find("set:html") is { } html)
        {
            sb.Append("${").Append(Use("$$raw")).Append('(').Append(ToText(html)).Append(")}");
        }
        else if (element.Find("set:text") is { } text)
        {
            sb.Append("${").Append(ToText(text)).Append('}');
        }
        else
        {
            EmitNodes(element.Children, sb, isRoot);
        }
    }

    private void EmitHostElement(AstroElement element, StringBuilder sb, bool isRoot)
    {
        var isScript = element.Name == "script";
        // Custom properties are inherited, so there is no need to have them on each element.
        var hasVariables = isRoot && _styleVariables.Count > 0 && (element.Name == "html" || !UnstyledElements.Contains(element.Name));
        var classes = element.Find("class:list") is not null ? element.Attributes.FindAll(m => m.Name is "class" or "class:list") : [];
        var styles = hasVariables ? element.Attributes.FindAll(m => m.Name == "style") : [];

        sb.Append('<').Append(element.Name);

        foreach (var attribute in element.Attributes)
        {
            if (classes.Contains(attribute))
            {
                if (attribute == classes[0])
                {
                    EmitAttribute(sb, "class:list", $"[{string.Join(", ", classes.Select(ToText))}]");
                }
            }
            else if (!styles.Contains(attribute))
            {
                EmitAttribute(attribute, sb);
            }
        }

        if (hasVariables)
        {
            EmitAttribute(sb, "style", $"[{string.Join(", ", styles.Select(ToText).Append("$$vars"))}]");
        }

        if (_isScoped && !UnstyledElements.Contains(element.Name))
        {
            sb.Append(' ').Append(_scope);
        }

        sb.Append('>');

        // The white space of these is visible, or belongs to another language.
        var isPreformatted = element.Name is "pre" or "textarea" or "script" or "style" or "listing" or "plaintext";
        _preformatted += isPreformatted ? 1 : 0;

        if (isScript && element.Find("define:vars") is { } variables)
        {
            // Otherwise a second one would declare the same variables again.
            sb.Append("(function(){${").Append(Use("$$scriptVars")).Append('(').Append(ToText(variables)).Append(")}");
            EmitContent(element, sb, isRoot: false);
            sb.Append("})();");
        }
        else
        {
            EmitContent(element, sb, isRoot: false);
        }

        _preformatted -= isPreformatted ? 1 : 0;

        if (element.HasEndTag)
        {
            sb.Append("</").Append(element.Name).Append('>');
        }
    }

    private void EmitAttribute(StringBuilder sb, string name, string value)
        => sb.Append("${").Append(Use("$$attr")).Append('(').Append(value).Append(", ").Append(CssModules.JsString(name)).Append(")}");

    private void EmitAttribute(AstroAttribute attribute, StringBuilder sb)
    {
        if (IsDirective(attribute))
        {
            return;
        }

        switch (attribute.Kind)
        {
            case AstroAttributeKind.Empty:
                sb.Append(' ').Append(attribute.Name);
                break;
            case AstroAttributeKind.Text:
                var quote = attribute.Text.Contains('"') ? '\'' : '"';
                sb.Append(' ').Append(attribute.Name).Append('=').Append(quote);
                AppendText(sb, attribute.Text);
                sb.Append(quote);
                break;
            case AstroAttributeKind.Expression:
                EmitAttribute(sb, attribute.Name, ToText(attribute));
                break;
            case AstroAttributeKind.Spread:
                sb.Append("${").Append(Use("$$spread")).Append('(').Append(ToText(attribute)).Append(")}");
                break;
        }
    }

    /// <summary>Tells whether an attribute is only meant for the compiler.</summary>
    private bool IsDirective(AstroAttribute attribute)
    {
        if (attribute.Name is "is:inline" or "is:raw" or "is:global" or "set:html" or "set:text" or "define:vars")
        {
            return true;
        }

        if (attribute.Name.StartsWith("transition:", StringComparison.Ordinal))
        {
            Warn($"'{attribute.Name}' is ignored, as view transitions are not supported.", attribute.Start);
            return true;
        }

        return false;
    }

    private void EmitSlot(AstroElement element, StringBuilder sb, bool isRoot)
    {
        var name = element.Find("name") is { } attribute ? ToText(attribute) : "\"default\"";
        sb.Append("${").Append(Use("$$slot")).Append("($$result, slots, ").Append(name);

        if (HasContent(element.Children))
        {
            sb.Append(", async () => $$html`");
            EmitNodes(element.Children, sb, isRoot);
            sb.Append('`');
        }

        sb.Append(")}");
    }

    // -- scripts -------------------------------------------------------------------

    /// <summary>A script without attributes is a module, which may import others and be written
    /// in TypeScript. With any of them it is up to the browser.</summary>
    private static bool IsProcessedScript(AstroElement element)
        => element.Attributes.TrueForAll(m => m is { Name: "src", Kind: AstroAttributeKind.Text } or { Name: "hoist" });

    private void EmitScript(AstroElement element, StringBuilder sb)
    {
        var code = element.Find("src") is { } src
            ? $"import {CssModules.JsString(WebUtility.HtmlDecode(src.Text))};\n"
            : string.Concat(element.Children.OfType<AstroText>().Select(m => m.Value));

        if (string.IsNullOrWhiteSpace(code))
        {
            return;
        }

        if (_host is null)
        {
            Warn("The <script> is ignored, as it can only be bundled as part of a site, i.e. if the entry point is the directory with its pages. Use `is:inline` to keep the element as it is.", element.Start);
            return;
        }

        sb.Append("${").Append(Use("$$script")).Append("($$result, ").Append(CssModules.JsString(_host.AddScript(code))).Append(")}");
    }

    // -- components ----------------------------------------------------------------

    private void EmitComponent(AstroElement element, StringBuilder sb)
    {
        var name = element.Name;
        var root = name.Split('.', 2)[0];
        var props = new List<string>();
        var classes = element.Find("class:list") is not null ? element.Attributes.FindAll(m => m.Name is "class" or "class:list") : [];
        AstroAttribute? client = null;

        foreach (var attribute in element.Attributes)
        {
            if (attribute.Kind == AstroAttributeKind.Spread)
            {
                props.Add($"...{ToText(attribute)}");
            }
            else if (classes.Contains(attribute))
            {
                if (attribute == classes[0])
                {
                    props.Add($"\"class\": {Use("$$classes")}([{string.Join(", ", classes.Select(ToText))}])");
                }
            }
            else if (attribute.Name.StartsWith("client:", StringComparison.Ordinal))
            {
                client = attribute;
            }
            else if (attribute.Name == "server:defer")
            {
                Warn($"'server:defer' is ignored, as there is no server. <{name}> is part of the page.", attribute.Start);
            }
            else if (attribute.Name != "slot" && !IsDirective(attribute))
            {
                props.Add($"{CssModules.JsString(attribute.Name)}: {ToText(attribute)}");
            }
        }

        if (_isScoped)
        {
            // Has an effect if the component passes everything on to an element.
            props.Add($"\"{_scope}\": true");
        }

        var isClientOnly = client?.Name == "client:only" && _host is not null;
        (isClientOnly ? _clientOnly : _serverUsed).Add(root);

        sb.Append("${").Append(Use("$$render")).Append("($$result, ").Append(CssModules.JsString(name)).Append(", ")
            .Append(isClientOnly ? "null" : name).Append(", { ").AppendJoin(", ", props).Append(" }, ");
        EmitSlots(element, sb);

        if (client is not null && AddIsland(element, client) is { } island)
        {
            sb.Append(", ").Append(island);
        }

        sb.Append(")}");
    }

    private string? AddIsland(AstroElement element, AstroAttribute client)
    {
        var name = element.Name;

        if (_host is null)
        {
            Warn($"'{client.Name}' is ignored, as <{name}> can only become interactive as part of a site, i.e. if the entry point is the directory with its pages.", client.Start);
            return null;
        }

        var directive = client.Name["client:".Length..];

        if (directive is not ("load" or "idle" or "visible" or "media" or "only"))
        {
            throw new AstroException($"The directive '{client.Name}' is not known. Available: client:load, client:idle, client:visible, client:media, client:only.", client.Start);
        }

        var path = name.Split('.', 2);

        if (!_imports.TryGetValue(path[0], out var import))
        {
            throw new AstroException($"<{name}> has to be imported to be used with '{client.Name}'.", client.Start);
        }

        var exportName = (import.Name, path) switch
        {
            ("*", [_, var member]) => member,
            (_, [_, var member]) => $"{import.Name}.{member}",
            _ => import.Name,
        };
        var (url, key) = _host.AddIsland(new AstroIsland(import.Specifier, exportName, path[^1].Split('.')[^1], directive == "only"));
        return $"{{ client: \"{directive}\", value: {ToText(client)}, url: {CssModules.JsString(url)}, key: {CssModules.JsString(key)} }}";
    }

    // -- slots ---------------------------------------------------------------------

    private static bool HasContent(IReadOnlyList<AstroNode> nodes) => nodes.Any(m => m is not AstroText { IsBlank: true });

    private void EmitSlots(AstroElement element, StringBuilder sb)
    {
        if (element.Find("set:html") is not null || element.Find("set:text") is not null)
        {
            sb.Append("{ \"default\": async () => $$html`");
            EmitContent(element, sb, isRoot: true);
            sb.Append("` }");
        }
        else
        {
            EmitSlots(element.Children, sb);
        }
    }

    /// <summary>
    /// Writes the content of a component as an object with a function per slot. Which one
    /// something belongs to is up to its attribute <c>slot</c>. In an expression this may only
    /// be known when it is evaluated, e.g. for
    /// <c>{isLarge ? &lt;b slot="title" /> : &lt;i slot="footer" />}</c>. It then provides such an
    /// object as well.
    /// </summary>
    private void EmitSlots(IReadOnlyList<AstroNode> children, StringBuilder sb)
    {
        if (StackGuard.IsLow)
        {
            StackGuard.Continue(static m => m.Item1.EmitSlots(m.children, m.sb), (this, children, sb));
            return;
        }

        var slots = new Dictionary<string, List<AstroNode>>();
        var dynamic = new List<AstroExpression>();
        Add("\"default\"", null);

        foreach (var child in children)
        {
            if (child is AstroExpression expression)
            {
                var names = GetSlotNames(expression);

                if (names.Count > 1)
                {
                    dynamic.Add(expression);
                }
                else
                {
                    Add(names.FirstOrDefault() ?? "\"default\"", child);
                }
            }
            else
            {
                Add(GetSlotName(child) ?? "\"default\"", child);
            }
        }

        if (dynamic.Count > 0)
        {
            sb.Append(Use("$$mergeSlots")).Append('(');
        }

        sb.Append("{ ");

        foreach (var (name, nodes) in slots)
        {
            if (HasContent(nodes))
            {
                sb.Append(name).Append(": async () => $$html`");
                EmitNodes(nodes, sb, isRoot: true);
                sb.Append("`, ");
            }
        }

        sb.Append('}');

        foreach (var expression in dynamic)
        {
            sb.Append(", ");

            foreach (var part in expression.Parts)
            {
                if (part.Text is not null)
                {
                    sb.Append(part.Text);
                }
                else
                {
                    sb.Append('(');
                    EmitSlots(part.Markup, sb);
                    sb.Append(')');
                }
            }
        }

        if (dynamic.Count > 0)
        {
            sb.Append(')');
        }

        void Add(string name, AstroNode? node)
        {
            if (!slots.TryGetValue(name, out var nodes))
            {
                slots.Add(name, nodes = []);
            }

            if (node is not null)
            {
                nodes.Add(WithoutSlot(node));
            }
        }
    }

    private string? GetSlotName(AstroNode node)
        => (node as AstroElement)?.Find("slot") is not { } slot ? null
            : slot.Kind == AstroAttributeKind.Expression ? $"[{ToText(slot)}]"
            : CssModules.JsString(slot.Text);

    /// <summary>Lists the slots that an expression has content for. White space does not count
    /// as such, everything else without a name is for the default one.</summary>
    private List<string> GetSlotNames(AstroExpression expression) => expression.Parts
        .SelectMany(m => m.Markup)
        .Where(m => m is not AstroText { IsBlank: true })
        .Select(m => GetSlotName(m) ?? "\"default\"")
        .Distinct()
        .ToList();

    /// <summary>The attribute has served its purpose, and would have another meaning in the
    /// output: there it is about the slots of custom elements.</summary>
    private static AstroNode WithoutSlot(AstroNode node)
    {
        var pending = new Stack<AstroNode>([node]);

        while (pending.TryPop(out var current))
        {
            if (current is AstroElement element)
            {
                element.Attributes.RemoveAll(m => m.Name == "slot");
            }
            else if (current is AstroExpression expression)
            {
                foreach (var child in expression.Parts.SelectMany(m => m.Markup))
                {
                    pending.Push(child);
                }
            }
        }

        return node;
    }

    /// <summary>Adds what is within a template literal but not meant for JavaScript.</summary>
    private static void AppendText(StringBuilder sb, string text)
        => sb.Append(text.Replace("\\", "\\\\").Replace("`", "\\`").Replace("${", "\\${"));
}
