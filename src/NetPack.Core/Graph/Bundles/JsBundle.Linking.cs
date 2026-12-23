namespace NetPack.Graph.Bundles;

using System.Collections.Generic;
using System.Linq;
using NetPack.Syntax.Ast;
using NetPack.Fragments;
using NetPack.Syntax;
using GraphNode = NetPack.Graph.Node;
using Ast = NetPack.Syntax.Ast;

/// <summary>
/// Turns the <c>import</c> and <c>export</c> statements of a module into the calls of
/// the module runtime (see <see cref="JsRuntime"/>). What follows applies to ES modules
/// only; CommonJS code already is what the factories expect.
///
/// Usually, an export is assigned right after its declaration (<c>exports.a = a;</c>)
/// and an import copies it (<c>const { a } = require(1);</c>). That is not enough where
/// <see cref="ModuleLinks"/> finds a binding to be live. Then the export is a getter,
/// which is available before anything else runs, and the import looks the value up each
/// time (<c>__i0.a</c>).
///
/// Imports always go first, no matter where they are written, as the language demands.
/// </summary>
public sealed partial class JsBundle
{
    internal sealed partial class JsxToJavaScriptTranspiler
    {
        private readonly ModuleLinks _links = bundle._context.Links;
        // The modules that are provided by the environment, and the names they have here.
        private readonly Dictionary<string, string> _provided = new(System.StringComparer.Ordinal);
        private readonly List<Ast.Statement> _bundleImports = [];

        // The state of the module that is currently processed.
        private ModuleLink _link = null!;
        private string _moduleName = "module";
        private string _exportsName = "exports";
        private string _requireName = "require";
        private Dictionary<string, (string Module, string Name)> _followed = [];
        private string? _prefix;
        private int _locals;

        private void Begin(ModuleLink link, JsFragment fragment)
        {
            _link = link;
            _current = fragment;
            _followed = [];
            _prefix = null;
            _locals = 0;
            _moduleName = ParameterName("module");
            _exportsName = ParameterName("exports");
            _requireName = ParameterName("require");
        }

        // An ES module may use these names for itself.
        private string ParameterName(string name)
            => _link.IsEsModule && IsTaken(name) ? $"__{name}" : name;

        private bool IsTaken(string name)
            => _link.Declared.Contains(name) || _link.Redeclared.Contains(name) || _link.Imports.ContainsKey(name);

        private bool IsMarked(ModuleLink link)
            // A bundle in one of these formats is used by CommonJS code.
            => link.IsMarked || (_format.HasRawExternals && link.IsEsModule && link.Exports.Count + link.Stars.Count > 0 && _bundle._context.Bundles.ContainsKey(link.Node));

        /// <summary>Makes up a variable that the module does not use.</summary>
        private string NewLocal()
        {
            if (_prefix is null)
            {
                _prefix = "__i";

                while (_current.Ast.Source.Contains(_prefix, System.StringComparison.Ordinal))
                {
                    _prefix += "_";
                }
            }

            return $"{_prefix}{_locals++}";
        }

        // -- module body ---------------------------------------------------------

        private List<Ast.Statement> LowerEsModule(IList<Ast.Statement> source)
        {
            var directives = new List<Ast.Statement>();
            var getters = new List<Ast.Node>();
            var imports = new List<Ast.Statement>();
            var body = new List<Ast.Statement>(source.Count + 4);
            var exports = new List<Ast.Statement>();
            var followStars = _link.Stars.Any(star => _links.CopiesStar(_link, star) is false);

            // An `export *` that is made of getters could not be overruled by a later
            // assignment, so then the module's own exports have to be there before.
            bool IsLive(ExportBinding binding) => _link.IsCyclic || followStars || _links.IsLive(_link, binding);

            foreach (var statement in source)
            {
                switch (statement)
                {
                    case Ast.EmptyStatement or Ast.TypeOnlyDeclaration:
                        break;
                    case Ast.ExpressionStatement { Expression: Ast.StringLiteral } when body.Count == 0:
                        directives.Add(statement);
                        break;
                    case Ast.ImportDeclaration import:
                        LowerImport(import, imports);
                        break;
                    case Ast.ExportAllDeclaration all:
                        LowerExportAll(all, imports, getters);
                        break;
                    case Ast.ExportNamedDeclaration { Declaration: { } declaration }:
                        LowerExportedDeclaration((Ast.Statement)Visit(declaration)!);
                        break;
                    case Ast.ExportNamedDeclaration { Source: not null } list:
                        LowerExportFrom(list);
                        break;
                    case Ast.ExportNamedDeclaration list:
                        LowerExportList(list);
                        break;
                    case Ast.ExportDefaultDeclaration export:
                        LowerExportDefault(export);
                        break;
                    default:
                        body.Add((Ast.Statement)Visit(statement)!);
                        break;
                }
            }

            var result = new List<Ast.Statement>(directives.Count + imports.Count + body.Count + exports.Count + 1);
            result.AddRange(directives);

            if (IsMarked(_link))
            {
                result.Add(Call("e", new Ast.Identifier(_exportsName)));
            }

            if (getters.Count > 0)
            {
                result.Add(Call("d", new Ast.Identifier(_exportsName), new Ast.ObjectExpression(getters)));
            }

            result.AddRange(imports);
            result.AddRange(body);
            result.AddRange(exports);

            if (_followed.Count > 0)
            {
                new ImportFollower(_followed).Rewrite(result);
            }

            return result;

            void Export(string name, Ast.Expression value, bool live, List<Ast.Statement> output)
            {
                if (live)
                {
                    getters.Add(Getter(name, value));
                }
                else
                {
                    output.Add(new Ast.ExpressionStatement(SetExport(name, value)));
                }
            }

            void LowerExportedDeclaration(Ast.Statement declaration)
            {
                body.Add(declaration);
                var names = new List<string>();

                switch (declaration)
                {
                    case Ast.VariableStatement variable:
                        foreach (var declarator in variable.Declarations)
                        {
                            Ast.BindingNames.Collect(declarator.Id, names);
                        }
                        break;
                    case Ast.FunctionDeclaration { Id: { } id }:
                        names.Add(id.Name);
                        break;
                    case Ast.ClassDeclaration { Id: { } id }:
                        names.Add(id.Name);
                        break;
                }

                foreach (var name in names)
                {
                    Export(name, new Ast.Identifier(name), IsLive(new ExportBinding(name, null, null)), body);
                }
            }

            void LowerExportList(Ast.ExportNamedDeclaration list)
            {
                foreach (var specifier in list.Specifiers)
                {
                    var name = ModuleLinks.NameOf(specifier.Exported);

                    // The name of a type can be exported like any other one (and an empty
                    // binding would not even be valid otherwise).
                    if (!list.TypeOnly && !specifier.TypeOnly && _link.Exports.TryGetValue(name, out var binding) && IsDeclared(binding))
                    {
                        Export(name, new Ast.Identifier(ModuleLinks.NameOf(specifier.Local)), IsLive(binding), exports);
                    }
                }
            }

            void LowerExportFrom(Ast.ExportNamedDeclaration list)
            {
                var specifiers = list.Specifiers.Where(m => !m.TypeOnly).ToList();

                if (list.TypeOnly || (specifiers.Count == 0 && list.Specifiers.Count > 0))
                {
                    return;
                }

                var target = Resolve(list, list.Source!);

                if (target.Kind == TargetKind.None)
                {
                    return;
                }

                if (specifiers.Any(m => IsLive(_link.Exports[ModuleLinks.NameOf(m.Exported)])))
                {
                    var local = NewLocal();
                    imports.Add(Const(local, target.Load()));

                    foreach (var specifier in specifiers)
                    {
                        var name = ModuleLinks.NameOf(specifier.Exported);
                        getters.Add(Getter(name, Member(target, new Ast.Identifier(local), ModuleLinks.NameOf(specifier.Local))));
                    }
                }
                else if (specifiers.Count == 0)
                {
                    imports.Add(new Ast.ExpressionStatement(target.Load()));
                }
                else
                {
                    var assignments = specifiers.Select(m => (Ast.Expression)SetExport(
                        ModuleLinks.NameOf(m.Exported),
                        Member(target, target.Load(), ModuleLinks.NameOf(m.Local)))).ToList();
                    imports.Add(new Ast.ExpressionStatement(assignments.Count == 1 ? assignments[0] : new Ast.SequenceExpression(assignments)));
                }
            }

            void LowerExportDefault(Ast.ExportDefaultDeclaration export)
            {
                var declaration = Visit(export.Declaration)!;
                var live = IsLive(_link.Exports.GetValueOrDefault("default") ?? new ExportBinding(null, null, null));

                switch (declaration)
                {
                    case Ast.TypeOnlyDeclaration or Ast.EmptyStatement:
                        break;
                    case Ast.FunctionDeclaration { Id: { } id }:
                        body.Add((Ast.Statement)declaration);
                        Export("default", new Ast.Identifier(id.Name), live, body);
                        break;
                    case Ast.ClassDeclaration { Id: { } id }:
                        body.Add((Ast.Statement)declaration);
                        Export("default", new Ast.Identifier(id.Name), live, body);
                        break;
                    case Ast.FunctionDeclaration function when live:
                        function.Id = new Ast.Identifier(NewLocal());
                        body.Add(function);
                        Export("default", new Ast.Identifier(function.Id.Name), live, body);
                        break;
                    default:
                        var value = declaration switch
                        {
                            Ast.FunctionDeclaration f => new Ast.FunctionExpression(null, f.Parameters, f.Body, f.Async, f.Generator),
                            Ast.ClassDeclaration c => new Ast.ClassExpression(null, c.SuperClass, c.Body),
                            _ => (Ast.Expression)declaration,
                        };

                        if (live)
                        {
                            var local = NewLocal();
                            body.Add(Const(local, value));
                            value = new Ast.Identifier(local);
                        }

                        Export("default", value, live, body);
                        break;
                }
            }
        }

        // `interface A {} … export { A };` is fine in TypeScript, but there is no `A` later.
        private bool IsDeclared(ExportBinding binding)
        {
            if (binding.Local is not { } name || _link.Declared.Contains(name) || _link.Redeclared.Contains(name))
            {
                return true;
            }

            _nestedVars ??= [];

            if (!ReferenceEquals(_nestedVarsOf, _link))
            {
                _nestedVars.Clear();
                _nestedVarsOf = _link;
                VarCollector.Collect(_current.Ast.Body, _nestedVars);
            }

            return _nestedVars.Contains(name);
        }

        private HashSet<string>? _nestedVars;
        private ModuleLink? _nestedVarsOf;

        private void LowerExportAll(Ast.ExportAllDeclaration node, List<Ast.Statement> imports, List<Ast.Node> getters)
        {
            var target = Resolve(node, node.Source);

            if (target.Kind == TargetKind.None)
            {
                return;
            }

            if (node.Exported is { } ns)
            {
                var value = Namespace(target, target.Load());

                if (_link.IsCyclic || _link.Stars.Any(star => _links.CopiesStar(_link, star) is false))
                {
                    var name = NewLocal();
                    imports.Add(Const(name, value));
                    getters.Add(Getter(ns.Name, new Ast.Identifier(name)));
                }
                else
                {
                    imports.Add(new Ast.ExpressionStatement(SetExport(ns.Name, value)));
                }

                return;
            }

            if (target.Node is null || _links.CopiesStar(_link, target.Node) is null)
            {
                // The names are only known at runtime, or `default` has to be left out.
                imports.Add(Call("s", new Ast.Identifier(_exportsName), target.Load()));
                return;
            }

            if (_links.CopiesStar(_link, target.Node) is true)
            {
                var assign = new Ast.MemberExpression(new Ast.Identifier("Object"), new Ast.Identifier("assign"), false, false);
                imports.Add(new Ast.ExpressionStatement(new Ast.CallExpression(assign, [new Ast.Identifier(_exportsName), target.Load()], false)));
                return;
            }

            // While modules wait for each other, all names have to be there right away.
            var names = _links.GetExportNames(target.Node, out var complete);
            var local = NewLocal();
            imports.Add(Const(local, target.Load()));

            foreach (var name in names)
            {
                if (name != "default" && !_link.Exports.ContainsKey(name) && !getters.OfType<Ast.Property>().Any(m => ModuleLinks.NameOf(m.Key) == name))
                {
                    getters.Add(Getter(name, Member(target, new Ast.Identifier(local), name)));
                }
            }

            if (!complete)
            {
                imports.Add(Call("s", new Ast.Identifier(_exportsName), new Ast.Identifier(local), new Ast.NumericLiteral("1")));
            }
        }

        private void LowerImport(Ast.ImportDeclaration node, List<Ast.Statement> output)
        {
            var specifiers = node.Specifiers.Where(m => m is not Ast.ImportSpecifier { TypeOnly: true }).ToList();

            if (node.TypeOnly || (specifiers.Count == 0 && node.Specifiers.Count > 0))
            {
                return; // only types, which do not exist at runtime
            }

            var target = Resolve(node, node.Source);

            if (specifiers.Count == 0)
            {
                if (target.Kind is not (TargetKind.None or TargetKind.File))
                {
                    output.Add(new Ast.ExpressionStatement(target.Load()));
                }

                return;
            }

            var declarators = new List<Ast.VariableDeclarator>();
            var properties = new List<Ast.Node>();
            var ns = specifiers.OfType<Ast.ImportNamespaceSpecifier>().FirstOrDefault()?.Local.Name;
            var source = ns;

            if (ns is not null)
            {
                declarators.Add(new Ast.VariableDeclarator(new Ast.Identifier(ns), Namespace(target, target.Load())));
            }

            foreach (var specifier in specifiers)
            {
                var name = specifier switch
                {
                    Ast.ImportDefaultSpecifier => "default",
                    Ast.ImportSpecifier named => ModuleLinks.NameOf(named.Imported),
                    _ => null,
                };

                if (name is null)
                {
                    continue;
                }

                if (target is { Kind: TargetKind.EsModule, Node: not null } && _links.IsLive(_link, target.Node, name))
                {
                    if (source is null)
                    {
                        source = NewLocal();
                        declarators.Insert(0, new Ast.VariableDeclarator(new Ast.Identifier(source), target.Load()));
                    }

                    _followed[specifier.Local.Name] = (source, name);
                }
                else if (name == "default" && target.Kind != TargetKind.EsModule)
                {
                    declarators.Add(new Ast.VariableDeclarator(specifier.Local, Member(target, target.Load(), name)));
                }
                else
                {
                    // Both are new nodes on purpose: the parser shares a single one for
                    // `import { render }`, and the mangler must not rename the key.
                    Ast.Node key = CharUtil.IsIdentifierName(name) ? new Ast.Identifier(name) : MakeString(name);
                    properties.Add(new Ast.Property(key, specifier.Local, Ast.PropertyKind.Init, false, false, false));
                }
            }

            if (properties.Count > 0)
            {
                declarators.Add(new Ast.VariableDeclarator(
                    new Ast.ObjectExpression(properties),
                    source is not null ? new Ast.Identifier(source) : target.Load()));
            }

            output.Add(new Ast.VariableStatement(Ast.VariableKind.Const, declarators));
        }

        // -- targets ----------------------------------------------------------------

        private enum TargetKind
        {
            /// <summary>There is nothing at runtime, e.g. for a stylesheet.</summary>
            None,
            /// <summary>An emitted file, which stands for its URL.</summary>
            File,
            EsModule,
            CommonJs,
            Json,
        }

        /// <summary>What an <c>import</c> (or alike) refers to. <see cref="Load"/> gives a
        /// new expression for its exports with each call.</summary>
        private readonly record struct Target(TargetKind Kind, GraphNode? Node, System.Func<Ast.Expression> Load);

        private static IReadOnlyList<Ast.ImportAttribute> GetAttributes(Ast.Node reference) => reference switch
        {
            Ast.ImportDeclaration import => import.Attributes,
            Ast.ExportNamedDeclaration export => export.Attributes,
            Ast.ExportAllDeclaration export => export.Attributes,
            _ => [],
        };

        private Target Resolve(Ast.Node reference, Ast.StringLiteral specifier)
        {
            if (_current.Replacements.TryGetValue(reference, out var node))
            {
                return Resolve(node);
            }

            // Neither found nor declared as an external: up to the environment.
            var attributes = GetAttributes(reference);
            var key = string.Join('\0', attributes.Select(m => $"{m.Name}={m.Value}").Prepend(specifier.Value));

            if (!_provided.TryGetValue(key, out var name))
            {
                name = $"__u{_provided.Count}";
                _provided[key] = name;
                _bundleImports.Add(_format.ImportExternal(new Ast.Identifier(name), specifier.Value, attributes));
            }

            return new Target(_format.HasRawExternals ? TargetKind.CommonJs : TargetKind.EsModule, null, () => new Ast.Identifier(name));
        }

        private Target Resolve(GraphNode node)
        {
            if (_links.Get(node) is { } link)
            {
                var id = GetId(node);
                Ast.Expression Load() => link.IsAsync && _link.IsAsync
                    ? new Ast.AwaitExpression(RuntimeCall("a", IdLiteral(id), new Ast.Identifier(_moduleName)))
                    : new Ast.CallExpression(new Ast.Identifier(_requireName), [IdLiteral(id)], false);

                return new Target(
                    link.Fragment.IsJson ? TargetKind.Json : link.HasKnownExports ? TargetKind.EsModule : TargetKind.CommonJs,
                    node, Load);
            }

            if (_bundle._context.Assets.TryGetValue(node, out var asset))
            {
                return new Target(TargetKind.File, node, () => _bundle.TryGetInlineDataUri(node, _options) is { } inline
                    ? MakeString(inline)
                    : _format.AutoReference(asset.GetFileName()));
            }

            return new Target(TargetKind.None, node, () => new Ast.ObjectExpression([]));
        }

        /// <summary>Reads the export <paramref name="name"/> from the already loaded
        /// module <paramref name="exports"/>.</summary>
        private Ast.Expression Member(Target target, Ast.Expression exports, string name)
        {
            if (name == "default")
            {
                switch (target.Kind)
                {
                    case TargetKind.CommonJs:
                        return RuntimeCall("i", exports);
                    case TargetKind.File or TargetKind.Json:
                        return exports;
                }
            }

            var isPlain = CharUtil.IsIdentifierName(name);
            return new Ast.MemberExpression(exports, isPlain ? new Ast.Identifier(name) : MakeString(name), !isPlain, false);
        }

        private Ast.Expression Namespace(Target target, Ast.Expression exports) => target.Kind switch
        {
            TargetKind.CommonJs => RuntimeCall("n", exports),
            // The content may have a key called "default" itself.
            TargetKind.Json => new Ast.ObjectExpression([new Ast.SpreadElement(exports), Property("default", target.Load())]),
            TargetKind.File => new Ast.ObjectExpression([Property("default", exports)]),
            _ => exports,
        };

        private Ast.Expression LowerDynamicImport(GraphNode node, Ast.Expression? options)
        {
            if (_bundle._context.JsFragments.TryGetValue(node, out var fragment) && fragment is JsExternalFragment)
            {
                return _format.DynamicImport(MakeString(node.FileName), options is null ? null : (Ast.Expression)Visit(options)!);
            }

            if (_bundle._context.Bundles.TryGetValue(node, out var chunk) && chunk is JsBundle && !_bundle.IsStandalone)
            {
                // The chunk of a CommonJS module has nothing but a default export.
                var isWrapped = _links.Get(node) is { HasKnownExports: false };
                return _format.DynamicImport(chunk, isWrapped ? exports => RuntimeCall("n", exports) : null);
            }

            // Anything else (JSON, styles, assets, …) comes with this bundle, but as with
            // every `import()` nothing happens right away.
            var target = Resolve(node);
            var promise = new Ast.CallExpression(new Ast.MemberExpression(new Ast.Identifier("Promise"), new Ast.Identifier("resolve"), false, false), [], false);
            var then = new Ast.MemberExpression(promise, new Ast.Identifier("then"), false, false);
            var load = _links.Get(node) is { IsAsync: true }
                ? RuntimeCall("a", IdLiteral(GetId(node))) // gives a promise
                : Namespace(target, target.Load());
            return new Ast.CallExpression(then, [new Ast.ArrowFunctionExpression([], load, false)], false);
        }

        /// <summary>Lowers <c>new URL("./file", import.meta.url)</c>, where the file has got
        /// another name (or even became a part of this bundle).</summary>
        private Ast.Expression LowerUrl(GraphNode node, Ast.Expression name)
        {
            var url = _bundle.TryGetInlineDataUri(node, _options) is { } inline
                ? JsModuleFormat.ToUrl(MakeString(inline))
                : _format.UrlReference(_bundle.GetReference(node));

            // `./sprite.svg#icon`
            if (name is Ast.StringLiteral text && CssWriter.SplitUrl(text.Value).Suffix is { Length: > 0 } suffix && url is Ast.NewExpression { Arguments: [Ast.StringLiteral file, ..] } created)
            {
                created.Arguments[0] = MakeString($"{file.Value}{suffix}");
            }

            return url;
        }

        // -- building blocks ---------------------------------------------------------

        private Ast.CallExpression RuntimeCall(string helper, params Ast.Expression[] arguments)
            => new(new Ast.MemberExpression(new Ast.Identifier(_requireName), new Ast.Identifier(helper), false, false), [.. arguments], false);

        private Ast.ExpressionStatement Call(string helper, params Ast.Expression[] arguments)
            => new(RuntimeCall(helper, arguments));

        private static Ast.VariableStatement Const(string name, Ast.Expression value)
            => new(Ast.VariableKind.Const, [new Ast.VariableDeclarator(new Ast.Identifier(name), value)]);

        private static Ast.Property Getter(string name, Ast.Expression value)
            => Property(name, new Ast.ArrowFunctionExpression([], value, false));

        private static Ast.Property Property(string name, Ast.Expression value)
            => new(CharUtil.IsIdentifierName(name) ? new Ast.Identifier(name) : MakeString(name), value, Ast.PropertyKind.Init, false, false, false);

        private Ast.AssignmentExpression SetExport(string name, Ast.Expression value)
        {
            var isPlain = CharUtil.IsIdentifierName(name);
            var target = new Ast.MemberExpression(new Ast.Identifier(_exportsName), isPlain ? new Ast.Identifier(name) : MakeString(name), !isPlain, false);
            return new Ast.AssignmentExpression(TokenKind.Equals, target, value);
        }
    }
}
