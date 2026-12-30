namespace NetPack.Graph;

using System.Text.Json;
using NetPack.Graph.Visitors;
using NetPack.Json;
using NetPack.Syntax;

// Everything about Angular that needs the graph.
public partial class Traverse
{
    private sealed class AngularFramework(Traverse graph) : Framework
    {
        public override string Name => "angular";

        // These are always the ones of TypeScript, even if the project does not mention it.
        private DecoratorOptions _decorators;

        public override async Task Setup(string? packageRoot, TsConfigOptions tsConfig, bool isDevelopment)
        {
            _decorators = new(true, tsConfig.HasDecoratorMetadata, !tsConfig.HasDefinedFields(hasLegacyDecorators: true));

            if (!isDevelopment && await graph.ResolveFromNodeModules(graph._context.Root, AngularScripts.Runtime) is not null)
            {
                // The Angular CLI does the same: there are no checks that only help to find mistakes.
                graph.SetDefines(AngularScripts.AddDefines(graph._context.Defines));
            }
        }

        public override bool CanTransform(Node current, string content) => AngularScripts.HasCompilerAccess(current.FileName, content);

        public override Task<string> Transform(Node current, string content)
            => Task.FromResult($"import \"{AngularScripts.CompilerName}\";{content}");

        // Not from the package that needs it, which may not be able to see it.
        public override (string FileName, string Code)? FindModule(string name)
            => name == AngularScripts.CompilerName ? ("netpack-angular.js", AngularScripts.CompilerCode) : null;

        public override bool CanCompile(Node current, string content) => AngularScripts.HasDecorators(current.FileName, content);

        /// <summary>
        /// Prepares a file with components, services, etc. for Angular's JIT compiler, by means of
        /// the same transformation that the Angular CLI uses for it. The templates and stylesheets
        /// turn into imports. Requires <c>@angular/compiler-cli</c> to be installed.
        /// </summary>
        public override async Task<CompiledScript> Compile(Node current, string content)
        {
            var response = await graph.Transpile("angular", current.FileName, content, current.FileName);
            var result = response.Deserialize(SourceGenerationContext.Default.AngularCommandResult);

            foreach (var error in result?.Errors ?? [])
            {
                graph.Report(new BuildMessage(DiagnosticSeverity.Error, error.Text, current.FileName, error.Line, error.Column), $"{current.FileName}:{error.Line}:{error.Column}: {error.Text}");
            }

            return new(result?.Js ?? "", result is { Js: not null, Errors: null or { Count: 0 } }, _decorators);
        }
    }
}
