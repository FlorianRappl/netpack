namespace NetPack.Graph;

using System.Text;
using System.Text.RegularExpressions;
using AngleSharp;
using NetPack.Syntax;

// Everything about Vue that needs the graph.
public partial class Traverse
{
    private sealed class VueFramework(Traverse graph) : Framework
    {
        public override string Name => "vue";

        public override string Extension => ".vue";

        /// <summary>
        /// Compiles a Vue single-file component (.vue) into a virtual JavaScript module.
        /// AngleSharp splits the file into its top-level &lt;template&gt;, &lt;script&gt;
        /// and &lt;style&gt; blocks; <see cref="VueSfc"/> then assembles a module that
        /// exports the component (with the template attached as a string for Vue's
        /// runtime compiler, scoped styles applied, and CSS injected at runtime).
        /// Blocks carrying a <c>src</c> attribute are loaded from the referenced file.
        /// </summary>
        public override async Task<string> CompileComponent(Node current, string text)
        {
            using var document = Parse(text);

            // querySelectorAll does not descend into <template> content (it lives in a
            // separate fragment), so tags nested in the template are not seen as blocks.
            var templateEl = document.QuerySelector("template");
            var scriptEls = document.QuerySelectorAll("script").ToList();
            var styleEls = document.QuerySelectorAll("style").ToList();

            var setupEl = scriptEls.FirstOrDefault(s => s.HasAttribute("setup"));
            var classicEl = scriptEls.FirstOrDefault(s => !s.HasAttribute("setup"));

            var relative = Path.GetRelativePath(graph._context.Root, current.FileName).Replace('\\', '/');
            var scopeId = $"data-v-{Hash.Short(relative)}";

            var script = await ReadBlock(current, classicEl, isTemplate: false);
            var scriptSetup = await ReadBlock(current, setupEl, isTemplate: false);

            var styles = new List<VueStyleBlock>();
            var styleModules = new Dictionary<string, Dictionary<string, string>>();

            foreach (var styleEl in styleEls)
            {
                var css = await ReadBlock(current, styleEl, isTemplate: false) ?? "";
                css = await graph.PreprocessComponentStyle(css, current.FileName, styleEl.GetAttribute("lang"));
                var scoped = styleEl.HasAttribute("scoped");

                if (styleEl.GetAttribute("module") is { } moduleName)
                {
                    // Several blocks may contribute to the same name.
                    var name = moduleName.Length > 0 ? moduleName : "$style";
                    var classes = styleModules.GetValueOrDefault(name) ?? (styleModules[name] = []);
                    (var map, css) = CssModules.Rewrite(CssWriter.Parse(css), relative, hashClasses: true);

                    foreach (var (original, hashed) in map)
                    {
                        classes[original] = hashed;
                    }
                }

                if (scoped && css.Length > 0)
                {
                    css = CssModules.ApplyScope(CssWriter.Parse(css), $"[{scopeId}]");
                }

                styles.Add(new VueStyleBlock { Css = css, Scoped = scoped });
            }

            // Prefer build-time precompilation; fall back to the raw template string
            // (Vue's runtime compiler) for any construct outside the supported subset.
            var templateInfo = await ReadTemplateNodes(current, templateEl);
            string? templateMarkup = null;
            string? renderBody = null;
            IReadOnlyCollection<string> renderHelpers = [];
            IReadOnlyCollection<string> renderComponents = [];
            IReadOnlyCollection<string> renderDirectives = [];
            string? runtimeCompiler = null;

            if (templateInfo is { } info)
            {
                try
                {
                    var render = VueTemplateCompiler.Compile(info.Nodes);
                    renderBody = render.Body;
                    renderHelpers = render.Helpers;
                    renderComponents = render.Components;
                    renderDirectives = render.Directives;
                }
                catch (VueTemplateException)
                {
                    templateMarkup = info.Markup;
                    (renderComponents, renderDirectives) = VueTemplateCompiler.FindReferences(info.Nodes);
                    runtimeCompiler = await FindCompiler(current);
                }
            }

            var scopedCss = "";

            if (graph._pass is not null)
            {
                // The page has the styles, as it also has to look right without the script.
                scopedCss = string.Concat(styles.Select(m => $"{m.Css}\n"));
                styles = styles.ConvertAll(m => new VueStyleBlock { Css = "", Scoped = m.Scoped });
            }

            var descriptor = new VueDescriptor
            {
                Template = templateMarkup,
                RenderBody = renderBody,
                RenderHelpers = renderHelpers,
                RenderComponents = renderComponents,
                RenderDirectives = renderDirectives,
                RuntimeCompiler = runtimeCompiler,
                TemplateNames = setupEl?.GetAttribute("lang") is "ts" or "tsx" ? FindNames(templateInfo?.Markup ?? "") : null,
                StyleModules = styleModules,
                Script = script,
                ScriptSetup = scriptSetup,
                Styles = styles,
                RelativePath = relative,
                ScopeId = scopeId,
            };

            var source = "export default {};";
            var warnings = new List<VueSfcException>();

            try
            {
                source = VueSfc.Generate(descriptor, warnings);
            }
            catch (VueSfcException ex)
            {
                await ReportSfc(DiagnosticSeverity.Error, ex);
            }

            foreach (var warning in warnings)
            {
                await ReportSfc(DiagnosticSeverity.Warning, warning);
            }

            if (!string.IsNullOrWhiteSpace(scopedCss))
            {
                graph._componentStyles[current] = scopedCss;
                source = $"import \"{ComponentStyles}\";\n{source}";
            }

            return source;

            async Task ReportSfc(DiagnosticSeverity severity, VueSfcException ex)
            {
                var element = ex.Script == scriptSetup ? setupEl : classicEl;
                var file = element?.GetAttribute("src") is { Length: > 0 } src ? await graph.Resolve(current.ParentDir, src) : current.FileName;
                var content = file == current.FileName ? text : await File.ReadAllTextAsync(file);
                // The parser for HTML has made this of the line breaks, too.
                var before = content.ReplaceLineEndings("\n");
                var start = before.IndexOf(ex.Script.ReplaceLineEndings("\n"), StringComparison.Ordinal);
                before = before[..Math.Max(0, start)] + ex.Script[..ex.Offset];
                var message = new BuildMessage(severity, ex.Message, file, before.Count(m => m == '\n') + 1, before.Length - before.LastIndexOf('\n'));
                graph.Report(message, message.ToString());
            }
        }

        /// <summary>
        /// Parses a single-file component as HTML, apart from the names of the attributes. These are
        /// usually lowercase, which would make <c>v-model:firstName</c> refer to another prop.
        /// </summary>
        private AngleSharp.Html.Dom.IHtmlDocument Parse(string text)
            => new AngleSharp.Html.Parser.HtmlParser(new() { IsPreservingAttributeNames = true }, graph._browser).ParseDocument(text);

        /// <summary>
        /// The usual build of Vue for bundlers does not have the compiler for templates. There is a
        /// second one that adds it to the same runtime. On Node it is always there. Null is returned
        /// if it is not up to the bundle to provide Vue.
        /// </summary>
        private async Task<string?> FindCompiler(Node current)
        {
            const string name = "vue/dist/vue.esm-bundler.js";
            var isBundled = graph._context.Platform.UseBrowserField && !graph._context.ExternalPackages && !graph._context.Externals.Contains("vue") && !graph._context.Shared.Contains("vue");
            return isBundled && await graph.ResolveFromNodeModules(current.ParentDir, name) is not null ? name : null;
        }

        /// <summary>Lists everything in a template that could be the name of a variable. Tags and
        /// directives refer to one, too (<c>my-item</c> to <c>MyItem</c>).</summary>
        private static HashSet<string> FindNames(string template)
        {
            var names = new HashSet<string>();

            foreach (var match in Regex.EnumerateMatches(template, @"[\w$-]+"))
            {
                var name = template.Substring(match.Index, match.Length);
                names.Add(VueTemplateCompiler.Camelize(name));
                names.Add(VueTemplateCompiler.PascalName(name));
                names.UnionWith(name.Split('-')); // `a-b` is a subtraction as well
            }

            return names;
        }

        /// <summary>
        /// Returns the top-level DOM nodes of the <c>&lt;template&gt;</c> block (for
        /// build-time compilation) together with its serialized markup (for the runtime
        /// fallback). Honors a <c>src</c> attribute. Null when there is no template.
        /// </summary>
        private async Task<(IReadOnlyList<AngleSharp.Dom.INode> Nodes, string Markup)?> ReadTemplateNodes(
            Node current, AngleSharp.Dom.IElement? templateEl)
        {
            if (templateEl is null)
            {
                return null;
            }

            var src = templateEl.GetAttribute("src");

            if (!string.IsNullOrEmpty(src))
            {
                var path = await graph.Resolve(current.ParentDir, src);
                var text = await File.ReadAllTextAsync(path);
                var body = Parse(text).Body;
                var nodes = body?.ChildNodes.ToList() ?? new List<AngleSharp.Dom.INode>();
                return (nodes, (body?.InnerHtml ?? text).Trim());
            }

            if (templateEl is AngleSharp.Html.Dom.IHtmlTemplateElement tpl)
            {
                return (tpl.Content.ChildNodes.ToList(), tpl.Content.ToHtml().Trim());
            }

            return (templateEl.ChildNodes.ToList(), templateEl.InnerHtml.Trim());
        }

        /// <summary>
        /// Returns the text of a single SFC block. A block with a <c>src</c> attribute
        /// is read from the referenced file (resolved relative to the .vue file);
        /// otherwise the inline content is used. Template content is serialized from the
        /// element's template fragment.
        /// </summary>
        private async Task<string?> ReadBlock(Node current, AngleSharp.Dom.IElement? element, bool isTemplate)
        {
            if (element is null)
            {
                return null;
            }

            var src = element.GetAttribute("src");

            if (!string.IsNullOrEmpty(src))
            {
                var path = await graph.Resolve(current.ParentDir, src);
                var text = await File.ReadAllTextAsync(path);

                if (isTemplate)
                {
                    using var s = new MemoryStream(Encoding.UTF8.GetBytes(text));
                    var doc = await graph._browser.OpenAsync(res => res.Content(s));
                    return (doc.Body?.InnerHtml ?? text).Trim();
                }

                return text.Trim();
            }

            if (isTemplate)
            {
                // The template element keeps its markup in a separate content fragment.
                var markup = element is AngleSharp.Html.Dom.IHtmlTemplateElement tpl
                    ? tpl.Content.ToHtml()
                    : element.InnerHtml;
                return markup.Trim();
            }

            return element.TextContent.Trim();
        }
    }
}
