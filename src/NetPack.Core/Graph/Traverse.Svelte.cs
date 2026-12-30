namespace NetPack.Graph;

using System.Text.Json;
using NetPack.Graph.Astro;
using NetPack.Json;

// Everything about Svelte that needs the graph.
public partial class Traverse
{
    private sealed class SvelteFramework(Traverse graph) : Framework
    {
        public override string Name => "svelte";

        private string? _config;

        public override string Extension => ".svelte";

        /// <summary>
        /// Compiles a Svelte component (.svelte) by handing it to the Svelte compiler
        /// over the Node bridge (<see cref="NodeJs"/>) — the same IPC used for Sass /
        /// LESS / PostCSS. Before that the preprocessors of the project are applied, if there
        /// are any, and types are removed. The compiler emits an ES module that imports Svelte's
        /// runtime (bundled normally), so the result is parsed like any other JavaScript module.
        /// Requires <c>svelte</c> to be installed in the project.
        /// </summary>
        public override async Task<string> CompileComponent(Node current, string component)
        {
            string? content = component;
            var config = FindConfig();

            if (config is not null)
            {
                graph._context.WatchedFiles.TryAdd(config, true);
                content = (await Run("svelte-preprocess", current, content, config))?.Js;
            }

            // The styles are part of the script, unless somebody asks for files. If the
            // preprocessors failed that has been reported, and there is nothing to compile.
            var css = graph._context.HasDefaultCss && graph._pass is null ? "injected" : "external";
            var result = content is null ? null : await Run("svelte", current, SvelteScripts.EraseTypes(content), GetTarget(current), css, config ?? "");
            var source = result?.Js ?? "";

            if (!string.IsNullOrWhiteSpace(result?.Css))
            {
                graph._componentStyles[current] = result.Css;
                source = $"import \"{ComponentStyles}\";\n{source}";
            }

            if (graph._pass is { Kind: AstroPassKind.Server })
            {
                source = MarkSvelteComponent(source);
            }

            return source;
        }

        // Runes do not only exist in components.
        public override bool CanTransform(Node current, string content) => SvelteScripts.HasRunes(current.FileName);

        public override async Task<string> Transform(Node current, string content)
        {
            var script = current.Extension == ".ts" ? SvelteScripts.EraseScript(content) : content;
            return await Run("svelte-module", current, script, GetTarget(current)) is { Js: { } compiled } ? compiled : "";
        }

        private async Task<SvelteCommandResult?> Run(string command, Node current, string content, params string[] args)
        {
            var response = await graph.Transpile(command, current.FileName, [content, current.FileName, .. args]);
            var result = response.Deserialize(SourceGenerationContext.Default.SvelteCommandResult);

            foreach (var file in result?.Files ?? [])
            {
                graph._context.WatchedFiles.TryAdd(Path.GetFullPath(file, graph._context.Root), true);
            }

            return result;
        }

        /// <summary>What a component is compiled for. Those of the project can be replaced while the
        /// page is open.</summary>
        private string GetTarget(Node current)
            => !graph._context.Platform.HasDocument ? "server" : graph._devServer && !current.IsInPackage ? "hot" : "client";

        private string? FindConfig()
            => _config ??= new[] { "js", "mjs", "cjs", "ts", "mts" }.Select(m => Path.Combine(graph._context.Root, $"svelte.config.{m}")).FirstOrDefault(File.Exists);
    }
}
