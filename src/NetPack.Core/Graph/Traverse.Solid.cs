namespace NetPack.Graph;

using System.Text.Json;
using NetPack.Json;
using NetPack.Syntax;

// Everything about Solid that needs the graph.
public partial class Traverse
{
    private sealed class SolidFramework(Traverse graph, IReadOnlyList<string>? include) : Framework
    {
        // What belongs to Solid, or null if this is the only meaning of JSX in the project.
        private IReadOnlyList<GlobPattern>? _patterns;

        public override string Name => "solid";

        public override async Task Setup(string? packageRoot, TsConfigOptions tsConfig, bool isDevelopment)
        {
            var context = graph._context;
            _patterns = include?.SelectMany(ParsePath).ToList();
            context.UseSolid = _patterns is not null || await FindRuntime(packageRoot);

            if (!context.UseSolid)
            {
                return;
            }

            graph._njs.EnsureStarted();

            // Libraries provide their components as JSX for this condition, as only the
            // application knows what they have to be compiled for. During development there
            // is another build of Solid, which solid-refresh depends on.
            var isServing = graph._devServer && isDevelopment;
            context.UserConditions = [.. context.UserConditions, "solid", .. isServing ? new[] { "development" } : []];
            context.SolidRefresh = isServing && context.Platform.HasDocument
                && await graph.ResolveFromNodeModules(context.Root, "solid-refresh") is not null;
        }

        // Solid's JSX is not a `createElement`-style factory call, so netpack's own
        // JSX lowering must not run on it.
        public override bool CanTransform(Node current, string content) => graph._context.UseSolid && IsJsxFile(current) && IsIncluded(current);

        // A package only has JSX if it is made for Solid, since that is what the condition
        // is for. All others come with code that already runs.
        private bool IsIncluded(Node current)
            => _patterns is null || current.IsInPackage || _patterns.Any(m => m.IsMatch(current.FileName));

        /// <summary>Turns a path of the options into patterns. A folder stands for all files
        /// in it, and nobody has to say that it is one.</summary>
        private IEnumerable<GlobPattern> ParsePath(string path)
        {
            var root = graph._context.Root;
            var name = (Path.IsPathRooted(path) ? Path.GetRelativePath(root, path) : path).Replace('\\', '/').TrimEnd('/');

            while (name.StartsWith("./", StringComparison.Ordinal))
            {
                name = name[2..].TrimStart('/');
            }

            name = name is "" or "." ? "**" : name;
            var text = name.StartsWith("../", StringComparison.Ordinal) ? name : $"./{name}";
            var file = name.StartsWith('!') ? null : GlobPattern.Parse(text, root, root, withHidden: true);
            var folder = file is null || name.EndsWith("**", StringComparison.Ordinal) ? file : GlobPattern.Parse($"{text}/**", root, root, withHidden: true);

            if (file is null || folder is null)
            {
                throw new InvalidOperationException($"The path '{path}' for the framework 'solid' is not valid.");
            }

            if (!Directory.Exists(folder.Directory) && !File.Exists(folder.Directory))
            {
                // Otherwise the components would silently be taken for those of React.
                var missing = $"The path '{path}' for the framework 'solid' does not exist in '{root}'.";
                graph.Report(new BuildMessage(DiagnosticSeverity.Warning, missing), missing);
            }

            return [file, folder];
        }

        public override bool IsOpaque => true;

        /// <summary>
        /// Compiles a Solid JSX/TSX source with <c>babel-preset-solid</c> over the Node
        /// bridge (<see cref="NodeJs"/>) — the same IPC used for Sass/Svelte. The result
        /// is plain JavaScript (Solid's dom-expressions output, importing its runtime
        /// from <c>solid-js/web</c>), parsed like any other module. Requires
        /// <c>@babel/core</c> and <c>babel-preset-solid</c> to be installed.
        /// </summary>
        public override async Task<string> Transform(Node current, string content)
        {
            var target = !graph._context.Platform.HasDocument ? "server" : graph._context.SolidRefresh && !current.IsInPackage ? "hot" : "client";
            var response = await graph.Transpile("solid", current.FileName, content, current.FileName, target, graph._context.IsHydratable ? "true" : "");
            var result = response.Deserialize(SourceGenerationContext.Default.SolidCommandResult);
            return result?.Js ?? "";
        }

        /// <summary>True for a JSX-bearing source file (<c>.jsx</c>/<c>.tsx</c>).</summary>
        private static bool IsJsxFile(Node current)
        {
            var ext = current.Extension.ToLowerInvariant();
            return ext is ".jsx" or ".tsx";
        }

        /// <summary>
        /// Detects whether the project targets Solid.js: <c>solid-js</c> is a
        /// dependency and <c>react</c> is not. In that case JSX files are compiled
        /// with Solid's official transform (<c>babel-preset-solid</c>) over the Node
        /// bridge rather than netpack's <c>createElement</c> lowering.
        /// </summary>
        private static async Task<bool> FindRuntime(string? root)
        {
            if (root is null)
            {
                return false;
            }

            var packageJsonPath = Path.Combine(root, "package.json");

            if (!File.Exists(packageJsonPath))
            {
                return false;
            }

            try
            {
                using var packageJson = File.OpenRead(packageJsonPath);
                using var jsonDoc = await JsonDocument.ParseAsync(packageJson);
                var jsonObj = jsonDoc.RootElement;

                return HasDependency(jsonObj, "solid-js") && !HasDependency(jsonObj, "react");
            }
            catch
            {
                return false;
            }

            static bool HasDependency(JsonElement rootElement, string name)
                => Has(rootElement, "dependencies", name)
                    || Has(rootElement, "devDependencies", name)
                    || Has(rootElement, "peerDependencies", name)
                    || Has(rootElement, "optionalDependencies", name);

            static bool Has(JsonElement rootElement, string section, string name)
                => rootElement.TryGetProperty(section, out var depObj)
                    && depObj.ValueKind == JsonValueKind.Object
                    && depObj.TryGetProperty(name, out _);
        }
    }
}
