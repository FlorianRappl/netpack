namespace NetPack.Graph.Bundles;

using System;
using System.Collections.Generic;
using Ast = NetPack.Syntax.Ast;

/// <summary>What the root module of a bundle exports.</summary>
/// <param name="IsEsModule">True when these are the exports of an ES module. A CommonJS
/// module instead has a single value, which may be anything.</param>
/// <param name="Names">The names an ES module exports.</param>
/// <param name="Provided">The externals of which an ES module passes on all exports, so
/// the names are only known to the environment.</param>
internal sealed record RootExports(bool IsEsModule, IReadOnlyList<string> Names, IReadOnlyList<string> Provided);

/// <summary>
/// Strategy for a JavaScript output module format — the "envelope" a
/// <see cref="JsBundle"/> is emitted in. It abstracts every format-specific
/// decision the bundle otherwise has no opinion about:
///
/// <list type="bullet">
///   <item>how the bundle imports a sibling bundle netpack emitted (a shared chunk);</item>
///   <item>how an external is loaded;</item>
///   <item>how the shared registry / entry module is exported;</item>
///   <item>how a module-relative reference (dynamic-import chunk or asset URL) is
///     resolved at runtime, and how a dynamic <c>import()</c> is written;</item>
///   <item>how the whole assembled bundle is wrapped.</item>
/// </list>
///
/// The registry (<c>__m</c>) and the lazy <c>require</c> runtime (<c>__r</c>) are
/// plain in-bundle JavaScript and therefore format-agnostic; only the linkage at
/// the module boundary differs between formats.
/// </summary>
abstract class JsModuleFormat
{
    protected static Ast.StringLiteral MakeString(string text) => new(text, text);

    /// <summary>The <c>--public-path</c> prefix applied to every emitted-file
    /// reference this format writes (see <see cref="Ref"/>). Empty by default.</summary>
    public string PublicPath { get; set; } = "";

    /// <summary>The name of the bundle that is written, see <see cref="Bundle.BaseName"/>.</summary>
    public string BundleName { get; set; } = "";

    /// <summary>True when the file as a whole is strict code, as ES modules are.</summary>
    public virtual bool IsStrict => false;

    /// <summary>True when the bundle can wait for its root module to become ready.</summary>
    public virtual bool CanAwait => false;

    /// <summary>True when loading an external yields what its <c>module.exports</c> is,
    /// false when it yields a module namespace.</summary>
    public virtual bool HasRawExternals => false;

    /// <summary>The runtime specifier for an emitted sibling file — document
    /// relative by default, or under <see cref="PublicPath"/> when set.</summary>
    protected string Ref(string fileName) => Helpers.PublicUrl(PublicPath, fileName);

    /// <summary>The reference to an emitted file for <c>require</c>, which looks for files.
    /// What they can be downloaded from does not matter to it.</summary>
    protected static string RequireRef(string fileName) => Helpers.PublicUrl("", fileName);

    /// <summary>Imports a sibling bundle netpack emitted (a shared chunk), binding
    /// its registry to <paramref name="local"/>.</summary>
    public abstract Ast.Statement ImportSharedBundle(Ast.Identifier local, Bundle bundle);

    /// <summary>Loads a dependency that is left out of the bundle, binding it to
    /// <paramref name="local"/> (see <see cref="HasRawExternals"/>). The
    /// <paramref name="attributes"/> only exist for ES modules.</summary>
    public abstract Ast.Statement ImportExternal(Ast.Identifier local, string specifier, IReadOnlyList<Ast.ImportAttribute> attributes);

    /// <summary>Exports the shared registry object <paramref name="registry"/>
    /// (emitted by shared bundles, consumed via <see cref="ImportSharedBundle"/>).</summary>
    public abstract IReadOnlyList<Ast.Statement> ExportRegistry(Ast.Identifier registry);

    /// <summary>Exports the entry bundle, given the root module's
    /// <c>require(id)</c> result and what is known about its exports.</summary>
    public abstract IReadOnlyList<Ast.Statement> ExportRoot(Ast.Expression rootRequire, RootExports exports);

    /// <summary>The expression a module-relative reference (a dynamic-import chunk
    /// or an emitted asset) resolves to at runtime.</summary>
    public abstract Ast.Expression AutoReference(string fileName);

    /// <summary>The same as an instance of <c>URL</c>.</summary>
    public Ast.Expression UrlReference(string fileName)
        => AutoReference(fileName) is Ast.MemberExpression { Object: Ast.NewExpression url } ? url : ToUrl(AutoReference(fileName));

    /// <summary>Creates an instance of <c>URL</c> from a text.</summary>
    public static Ast.NewExpression ToUrl(Ast.Expression value) => new(new Ast.Identifier("URL"), [value]);

    /// <summary>
    /// What takes the place of <c>import.meta.{property}</c> (or of <c>import.meta</c> as
    /// a whole, given null) where only ES modules have it. Null keeps the expression.
    /// </summary>
    public virtual Ast.Expression? ImportMeta(string? property) => null;

    /// <summary>Loads a module that is not part of the build on demand.</summary>
    public virtual Ast.Expression DynamicImport(Ast.Expression target, Ast.Expression? options = null) => new Ast.ImportExpression(target, options);

    /// <summary>
    /// Loads a chunk on demand. For the chunk of a CommonJS module,
    /// <paramref name="convert"/> turns the value it exports into a module namespace.
    /// </summary>
    public virtual Ast.Expression DynamicImport(Bundle bundle, Func<Ast.Expression, Ast.Expression>? convert)
    {
        var chunk = DynamicImport(AutoReference(bundle.GetFileName()));

        // Such a value is the default export of the chunk.
        return convert is null ? chunk : Then(chunk, m => convert(new Ast.MemberExpression(m, new Ast.Identifier("default"), false, false)));
    }

    protected static Ast.Expression Then(Ast.Expression promise, Func<Ast.Expression, Ast.Expression> convert)
    {
        var then = new Ast.MemberExpression(promise, new Ast.Identifier("then"), false, false);
        var parameter = new Ast.Parameter(new Ast.Identifier("m"), null, false);
        return new Ast.CallExpression(then, [new Ast.ArrowFunctionExpression([parameter], convert(new Ast.Identifier("m")), false)], false);
    }

    /// <summary>Wraps the fully-assembled bundle in the format's envelope
    /// (identity by default — ESM and CommonJS need no wrapper).</summary>
    public virtual Ast.SourceFile Wrap(Ast.SourceFile module) => module;
}
