namespace NetPack.Graph;

using System.Collections.Concurrent;
using System.Text;
using NetPack.Config;
using NetPack.Fragments;
using NetPack.Graph.Astro;
using NetPack.Graph.Bundles;
using NetPack.Graph.Visitors;

// What the integrations of the frameworks have in common.
public partial class Traverse
{
    /// <summary>
    /// The integration of a framework, i.e. how to recognize what belongs to it, and how to turn
    /// that into JavaScript. There is one instance per build. All of them are always there and
    /// only become active for what they recognize, so that has to be cheap.
    /// </summary>
    private abstract class Framework
    {
        /// <summary>What it is called in the options, see <see cref="FrameworkConfig"/>.</summary>
        public abstract string Name { get; }

        /// <summary>Prepares the build once it is known what the project looks like.</summary>
        public virtual Task Setup(string? packageRoot, TsConfigOptions tsConfig, bool isDevelopment) => Task.CompletedTask;

        /// <summary>The extension of the single-file components, if there are any.</summary>
        public virtual string? Extension => null;

        /// <summary>Compiles a component to a JavaScript module.</summary>
        public virtual Task<string> CompileComponent(Node current, string content) => throw new NotSupportedException();

        /// <summary>Tells whether <see cref="Transform"/> applies to a script.</summary>
        public virtual bool CanTransform(Node current, string content) => false;

        /// <summary>
        /// Changes a script before anything else looks at it. This is done in every build, as
        /// the caches refer to the result.
        /// </summary>
        public virtual Task<string> Transform(Node current, string content) => throw new NotSupportedException();

        /// <summary>Set if what <see cref="Transform"/> provides must not be cached.</summary>
        public virtual bool IsOpaque => false;

        /// <summary>Tells whether <see cref="Compile"/> applies to a script.</summary>
        public virtual bool CanCompile(Node current, string content) => false;

        /// <summary>
        /// Compiles a script. In contrast to <see cref="Transform"/> this is skipped if the
        /// script did not change since the previous build.
        /// </summary>
        public virtual Task<CompiledScript> Compile(Node current, string content) => throw new NotSupportedException();

        /// <summary>Provides a module that the generated code imports, but that is not a file.</summary>
        public virtual (string FileName, string Code)? FindModule(string name) => null;
    }

    /// <summary>A script that is ready to be parsed. If it is not valid it is not cached.</summary>
    private readonly record struct CompiledScript(string Code, bool IsValid = true, DecoratorOptions? Decorators = null);

    // Scripts are handed to them in this order.
    private void SetFrameworks(IReadOnlyDictionary<string, FrameworkConfig> configs)
    {
        Framework[] all =
        [
            new SolidFramework(this, configs.GetValueOrDefault("solid")?.Include),
            new SvelteFramework(this),
            new AngularFramework(this),
            new VueFramework(this),
            new AstroFramework(this),
        ];
        _disabledFrameworks = Array.FindAll(all, m => configs.TryGetValue(m.Name, out var config) && config.Include is null);
        _frameworks = [.. all.Except(_disabledFrameworks)];
    }

    private async Task ProcessComponent(Framework framework, Node current, byte[] bytes, Bundle bundle)
    {
        var source = await framework.CompileComponent(current, DecodeText(bytes));
        var fragment = await ParseJsModule(bundle, current, source);
        _context.JsFragments.TryAdd(current, fragment);
    }

    // How a component refers to its styles, if these are not part of the script.
    private const string ComponentStyles = "netpack:styles";

    private readonly ConcurrentDictionary<Node, string> _componentStyles = [];

    /// <summary>Adds the styles of a component as if it imported a stylesheet.</summary>
    private async Task<Node> AddComponentStyles(Bundle bundle, Node component, string css)
    {
        var bytes = Encoding.UTF8.GetBytes(css);
        // Outside of a site an Astro component writes its styles by itself.
        var loader = component.Extension == ".astro" && _pass is not { Kind: AstroPassKind.Server } ? StyleTextLoader : null;
        var node = new Node($"{component.FileName}.css", bytes.Length) { Loader = loader };
        _context.Modules.TryAdd($"{component.FileName}?styles", node);
        await ProcessStyleSheet(node, bytes, bundle);
        component.Children.Add(node);
        return node;
    }

    private async Task<string> PreprocessComponentStyle(string css, string file, string? lang)
    {
        if (css.Length == 0)
        {
            return css;
        }

        if ((lang == "scss" || lang == "sass") && _context.Features.HasFlag(FeatureFlags.Sass))
        {
            return await TranspileSass(css, file);
        }

        if (lang == "less" && _context.Features.HasFlag(FeatureFlags.Less))
        {
            return await TranspileLess(css, file);
        }

        return css;
    }
}
