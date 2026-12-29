namespace NetPack.Graph.Bundles;

using System.Collections.Generic;
using System.Linq;
using System.Text;
using NetPack.Fragments;
using GraphNode = NetPack.Graph.Node;
using Ast = NetPack.Syntax.Ast;

/// <summary>
/// Decides what of a previous build can be used again. The content of a module alone does
/// not tell: `import { a } from "./b"` is written differently once `b` starts to modify
/// `a`, awaits something or becomes a chunk of its own. So everything that lowering looks
/// up elsewhere has to be part of the signature.
///
/// Builds that optimize are left out. What remains of a module then depends on the whole
/// program, and mangling works in place.
/// </summary>
public sealed partial class JsBundle
{
    internal sealed partial class JsxToJavaScriptTranspiler
    {
        /// <summary>
        /// The signature of everything the bundle is made from, or null if it has to be
        /// rendered in any case.
        /// </summary>
        public string? GetRenderSignature()
        {
            if (_options.IsOptimizing)
            {
                return null;
            }

            var context = _bundle._context;
            var referenced = _bundle.GetSharedBundles();
            var text = new StringBuilder();
            text.Append(_bundle.GetFileName()).Append('|').Append(_format.GetType().Name).Append('|').Append(_bundle.IsPrimary).Append('|').Append(_bundle.IsShared)
                .Append('|').Append(_options.SourceMaps).Append(_options.SourcesContent).Append('|').Append(_options.Banner)
                .Append('|').Append(_options.GlobalName).Append('|').AppendJoin(',', _options.Globals ?? new Dictionary<string, string>())
                .Append('|').Append(_options.Licenses).Append('|').Append(ResolveNativeRequire(referenced))
                .Append('|').Append(GetHelpers(referenced));

            if (context is { ReactRefresh: true, ReactRefreshRuntime: { } runtime })
            {
                text.Append('|').Append(GetId(runtime)).Append(referenced.Append(_bundle).Any(m => m.Items.Contains(runtime)));
            }

            foreach (var bundle in referenced)
            {
                text.Append('|').Append(bundle.GetFileName());
            }

            if (_links.Get(_bundle.Root) is { } root)
            {
                var exports = GetRootExports(root);
                text.Append('|').Append(GetId(root.Node)).Append(root.IsAsync).Append(exports.IsEsModule)
                    .Append(string.Join(',', exports.Names)).Append(string.Join(',', exports.Provided));
            }

            foreach (var node in _bundle.Items)
            {
                if (_links.Get(node) is { } link)
                {
                    text.Append('\n').Append(_links.Duplicates.Contains(node)).Append(GetSignature(link));
                }
            }

            return Hash.OfContent(_bundle.Name, text.ToString());
        }

        /// <summary>
        /// Some modules leave something in the head of the bundle when they are lowered,
        /// which would be missing if that was skipped.
        /// </summary>
        private bool CanReuse()
            => !_options.IsOptimizing
                && _format.IsStrict
                && !NeedsBundleHead(_current);

        /// <summary>Tells whether the module uses something that is not part of the build, for
        /// which the bundle needs an import.</summary>
        private static bool NeedsBundleHead(JsFragment fragment)
            => fragment is JsExternalFragment
                || fragment.Ast.Body.Any(m => m is Ast.ImportDeclaration or Ast.ExportNamedDeclaration { Source: not null } or Ast.ExportAllDeclaration && !fragment.Replacements.ContainsKey(m));

        private string GetSignature(ModuleLink link)
        {
            var context = _bundle._context;
            var fragment = link.Fragment;
            var node = link.Node;

            if (fragment is JsExternalFragment)
            {
                return $"{GetId(node)}:{node.Key}";
            }

            fragment.ContentHash ??= Hash.OfContent(node.FileName, fragment.Ast.Source);

            var text = new StringBuilder();
            text.Append(GetId(node)).Append(':').Append(fragment.ContentHash)
                .Append('|').Append(_format.GetType().Name).Append(_bundle.IsStandalone).Append('|').Append(_options.PublicPath).Append('|').Append(_options.InlineLimit)
                .Append('|').Append(_reloading).Append(context.ReactRefresh).Append(context.Platform.ShimDirname)
                .Append('|').Append(fragment.JsxFactory).Append('|').Append(fragment.JsxFragmentFactory).Append('|').Append(context.DefaultJsxImportModule)
                .Append('|').Append(link.IsCyclic).Append(link.IsAsync).Append(IsMarked(link))
                .Append(_bundle.IsPrimary && _bundle.Root == node);

            foreach (var (name, binding) in link.Exports)
            {
                text.Append('|').Append(name).Append(_links.IsLive(link, binding));
            }

            foreach (var star in link.Stars)
            {
                var copies = _links.CopiesStar(link, star);
                text.Append("|*").Append(copies);

                if (copies is false)
                {
                    text.Append(string.Join(',', _links.GetExportNames(star, out var complete))).Append(complete);
                }
            }

            foreach (var (reference, target) in fragment.Replacements)
            {
                text.Append('|').Append(GetId(target));

                if (reference is Ast.ImportExpression or Ast.NewExpression && context.Bundles.TryGetValue(target, out var chunk))
                {
                    text.Append(chunk.GetFileName()).Append(',').Append(chunk.BaseName);
                }

                if (_links.Get(target) is { } other)
                {
                    text.Append(other.HasKnownExports).Append(other.Fragment.IsJson).Append(other.IsAsync);

                    if (reference is Ast.ImportDeclaration import && other.HasKnownExports)
                    {
                        foreach (var specifier in import.Specifiers)
                        {
                            var name = specifier switch
                            {
                                Ast.ImportSpecifier named => ModuleLinks.NameOf(named.Imported),
                                Ast.ImportDefaultSpecifier => "default",
                                _ => null,
                            };

                            text.Append(name is not null && _links.IsLive(link, target, name));
                        }
                    }
                }
                else if (context.Assets.TryGetValue(target, out var asset))
                {
                    text.Append(asset.GetFileName());

                    if (IsInlined(target, asset, _options))
                    {
                        text.Append(Hash.Short(System.Convert.ToBase64String(asset.Content), 32));
                    }
                }
            }

            return Hash.OfContent(node.FileName, text.ToString());
        }
    }
}
