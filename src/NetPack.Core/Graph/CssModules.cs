namespace NetPack.Graph;

using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Css;
using AngleSharp.Css.Dom;

/// <summary>
/// Implements CSS-module handling: when a JavaScript/TypeScript module imports a
/// CSS file with named or default bindings, the CSS file is treated as a module.
/// Its class selectors are rewritten to hashed, collision-free names and the
/// import resolves to an object mapping each original class name to its hashed
/// counterpart. The (rewritten) CSS is injected at runtime via a &lt;style&gt;
/// element so the styles still apply.
/// </summary>
public static class CssModules
{
    // Matches a class selector `.name` (interpreted regex keeps this AOT-safe), or a
    // string, in which a dot has no meaning: `a[href$=".pdf"]`.
    private static readonly Regex ClassSelectorRegex = new(@"""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|\.((?:-?(?:[A-Za-z_]|[^\x00-\x7F]|\\.)|--)(?:[A-Za-z0-9_-]|[^\x00-\x7F]|\\.)*)");

    // Reserved words that cannot be used as `export const <name>` bindings; such
    // class names are still reachable through the default export map.
    private static readonly HashSet<string> Reserved =
    [
        "break", "case", "catch", "class", "const", "continue", "debugger",
        "default", "delete", "do", "else", "enum", "export", "extends", "false",
        "finally", "for", "function", "if", "import", "in", "instanceof", "new",
        "null", "return", "super", "switch", "this", "throw", "true", "try",
        "typeof", "var", "void", "while", "with", "yield", "let", "static",
        "await", "async", "implements", "interface", "package", "private",
        "protected", "public",
        // Used by the generated module itself.
        "__css", "__el",
    ];

    /// <summary>
    /// Rewrites the class selectors of <paramref name="sheet"/> in place (when
    /// <paramref name="hashClasses"/> is set), returning the original→hashed name
    /// map and the serialized CSS text.
    /// </summary>
    public static (Dictionary<string, string> Map, string Css) Rewrite(
        ICssStyleSheet sheet, string relativePath, bool hashClasses)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        if (hashClasses)
        {
            var suffix = Hash.Short(relativePath);
            RewriteRules(sheet.Rules, suffix, map);
        }

        return (map, CssWriter.Print(sheet, true));
    }

    private static void RewriteRules(IEnumerable<ICssRule> rules, string suffix, Dictionary<string, string> map)
    {
        foreach (var rule in rules)
        {
            if (rule is ICssStyleRule style)
            {
                var selector = ClassSelectorRegex.Replace(style.SelectorText, match =>
                {
                    if (!match.Groups[1].Success)
                    {
                        return match.Value;
                    }

                    var name = match.Groups[1].Value.Replace("\\", "");

                    if (!map.TryGetValue(name, out var hashed))
                    {
                        hashed = $"{name}_{suffix}";
                        map[name] = hashed;
                    }

                    return $".{match.Groups[1].Value}_{suffix}";
                });

                // Declarations that follow a nested rule, or are directly within a nested
                // `@media`, are a rule for `&`. Setting its selector would write it as such,
                // but contrary to the declarations `&` does not match pseudo-elements.
                if (selector != style.SelectorText)
                {
                    style.SelectorText = selector;
                }

                RewriteRules(style.Rules, suffix, map);
            }
            else if (rule is ICssGroupingRule grouping)
            {
                // @media / @supports blocks nest style rules.
                RewriteRules(grouping.Rules, suffix, map);
            }
        }
    }

    /// <summary>
    /// Rewrites every selector of <paramref name="sheet"/> to also require the
    /// <paramref name="scopeAttribute"/> (e.g. <c>[data-v-1a2b3c]</c>), implementing
    /// Vue's <c>&lt;style scoped&gt;</c>. Returns the serialized, scoped CSS.
    /// </summary>
    public static string ApplyScope(ICssStyleSheet sheet, string scopeAttribute)
    {
        ScopeRules(sheet.Rules, scopeAttribute);
        return CssWriter.Print(sheet, true);
    }

    private static void ScopeRules(IEnumerable<ICssRule> rules, string scopeAttribute)
    {
        foreach (var rule in rules)
        {
            if (rule is ICssStyleRule style)
            {
                // Nested rules are within the scope already.
                var selectors = SplitSelectors(style.SelectorText);
                style.SelectorText = string.Join(", ", selectors.Select(s => AppendScope(s.Trim(), scopeAttribute)));
            }
            else if (rule is ICssGroupingRule grouping)
            {
                ScopeRules(grouping.Rules, scopeAttribute);
            }
        }
    }

    // A comma may also be part of a selector, as in `:is(.a, .b)`.
    private static List<string> SplitSelectors(string text)
    {
        var selectors = new List<string>();
        var start = 0;
        var depth = 0;
        var quote = '\0';

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (c == '\\')
            {
                i++;
            }
            else if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c is '(' or '[')
            {
                depth++;
            }
            else if (c is ')' or ']')
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                selectors.Add(text[start..i]);
                start = i + 1;
            }
        }

        selectors.Add(text[start..]);
        return selectors;
    }

    private static string AppendScope(string selector, string scopeAttribute)
    {
        // Keep the scope attribute in front of a trailing pseudo-element (::before,
        // ::after, …) so the selector stays valid; otherwise append to the end.
        var idx = selector.IndexOf("::", System.StringComparison.Ordinal);
        return idx >= 0
            ? string.Concat(selector[..idx], scopeAttribute, selector[idx..])
            : string.Concat(selector, scopeAttribute);
    }

    /// <summary>
    /// Builds the virtual JavaScript module for a CSS import: it injects the CSS
    /// at runtime and exports the class-name map (named exports for identifier-safe
    /// names, plus a default export object covering every class).
    /// </summary>
    public static string GenerateModule(string css, IReadOnlyDictionary<string, string> map)
        => GenerateModuleWithReferences(css, map, 0);

    /// <summary>
    /// The same for a CSS text that refers to files, see <see cref="CssWriter.GetText"/>.
    /// A location is relative to the script, while the browser would relate it to the
    /// page, so it is up to the module to insert it. Without a text the module does not
    /// inject anything, for styles that the page contains already.
    /// </summary>
    internal static string GenerateModuleWithReferences(string? css, IReadOnlyDictionary<string, string> map, int references)
    {
        var sb = new StringBuilder();

        if (css is not null)
        {
            var text = AppendReferences(sb, css, references);
            sb.Append("const __css = ").Append(text).Append(";\n");
            sb.Append("if (typeof document !== \"undefined\") {\n");
            sb.Append("  const __el = document.createElement(\"style\");\n");
            sb.Append("  __el.textContent = __css;\n");
            sb.Append("  document.head.appendChild(__el);\n");
            sb.Append("}\n");
        }

        foreach (var (name, hashed) in map)
        {
            if (IsIdentifier(name) && !name.StartsWith("__u", StringComparison.Ordinal))
            {
                sb.Append("export const ").Append(name).Append(" = ").Append(JsString(hashed)).Append(";\n");
            }
        }

        sb.Append("export default { ");
        var first = true;
        foreach (var (name, hashed) in map)
        {
            if (!first) sb.Append(", ");
            first = false;
            sb.Append(JsString(name)).Append(": ").Append(JsString(hashed));
        }
        sb.Append(" };\n");

        return sb.ToString();
    }

    /// <summary>
    /// Generates the module for <c>import sheet from "./a.css" with { type: "css" }</c>,
    /// which does not apply the styles, but provides them as a <c>CSSStyleSheet</c>.
    /// </summary>
    internal static string GenerateStyleSheet(string css, int references)
    {
        var sb = new StringBuilder();
        var text = AppendReferences(sb, css, references);
        sb.Append("const __sheet = new CSSStyleSheet();\n");
        sb.Append("__sheet.replaceSync(").Append(text).Append(");\n");
        sb.Append("export default __sheet;\n");
        return sb.ToString();
    }

    /// <summary>Generates a module that only provides the text, see
    /// <see cref="CssMode.Export"/>.</summary>
    internal static string GenerateText(string css, int references)
    {
        var sb = new StringBuilder();
        var text = AppendReferences(sb, css, references);
        sb.Append("export const styles = ").Append(text).Append(";\n");
        return sb.ToString();
    }

    // Imports the files that the styles refer to, and returns an expression for the text.
    private static string AppendReferences(StringBuilder sb, string css, int references)
    {
        var text = JsString(css);

        for (var i = 0; i < references; i++)
        {
            var name = CssWriter.GetReferenceName(i);
            sb.Append("import __u").Append(i).Append(" from ").Append(JsString(name)).Append(";\n");
            text = text.Replace(name, $"\" + __u{i} + \"");
        }

        return text;
    }

    // Encodes a string as a JavaScript/JSON double-quoted literal. Written by
    // hand (rather than via JsonSerializer) so it stays trim/AOT-safe. Also
    // escapes U+2028/U+2029, which are legal in JSON but break JS string literals.
    public static string JsString(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');

        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\u2028': sb.Append("\\u2028"); break;
                case '\u2029': sb.Append("\\u2029"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static bool IsIdentifier(string name)
    {
        if (name.Length == 0 || Reserved.Contains(name))
        {
            return false;
        }

        if (!(char.IsLetter(name[0]) || name[0] is '_' or '$'))
        {
            return false;
        }

        for (var i = 1; i < name.Length; i++)
        {
            if (!(char.IsLetterOrDigit(name[i]) || name[i] is '_' or '$'))
            {
                return false;
            }
        }

        return true;
    }
}
