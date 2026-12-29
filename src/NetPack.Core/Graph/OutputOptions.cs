namespace NetPack.Graph;

/// <summary>How third-party license/legal comments are collected and emitted.</summary>
public enum LicenseMode
{
    /// <summary>Collect legal comments and place the relevant ones in each bundle's
    /// head, after any banner (default).</summary>
    Preamble,

    /// <summary>Do not collect or emit licenses.</summary>
    Skip,

    /// <summary>Collect package licenses into a <c>licenses.json</c> in the output
    /// directory (suffixed if a file of that name already exists).</summary>
    Json,

    /// <summary>Collect package licenses into a <c>licenses.spdx</c> (SPDX
    /// tag-value document) in the output directory.</summary>
    Spdx,
}

/// <summary>The JavaScript module format ("envelope") a JS bundle is emitted in.</summary>
public enum ModuleFormat
{
    /// <summary>Native ECMAScript modules — <c>import</c> / <c>export</c> (default).</summary>
    Esm,

    /// <summary>CommonJS — <c>require</c> / <c>module.exports</c>.</summary>
    CommonJs,

    /// <summary>Universal Module Definition.</summary>
    Umd,

    /// <summary>SystemJS <c>System.register</c>.</summary>
    SystemJs,
}

/// <summary>Where the source map of a JavaScript bundle ends up.</summary>
public enum SourceMapMode
{
    /// <summary>There is none (default).</summary>
    None,

    /// <summary>In a <c>.js.map</c> next to the bundle, which refers to it with a
    /// <c>sourceMappingURL</c> comment.</summary>
    Linked,

    /// <summary>Within the bundle, as the data URI of the comment.</summary>
    Inline,

    /// <summary>In a <c>.js.map</c> the bundle does not mention, e.g. to upload it to an
    /// error tracker without telling everyone about it.</summary>
    External,
}

public record OutputOptions
{
    public required bool IsOptimizing { get; init; }

    public required bool IsReloading { get; init; }

    /// <summary>Whether there is a Source Map v3 for each JS bundle, and where (the
    /// <c>--sourcemap</c> option).</summary>
    public SourceMapMode SourceMaps { get; init; }

    /// <summary>
    /// Puts the original code in the source maps, so that a debugger does not have to find
    /// the files. Defaults to <c>true</c>. Disabled with <c>--sources-content=false</c>.
    /// </summary>
    public bool SourcesContent { get; init; } = true;

    /// <summary>The output module format each JS bundle is wrapped in
    /// (default <see cref="ModuleFormat.Esm"/>).</summary>
    public ModuleFormat Format { get; init; } = ModuleFormat.Esm;

    /// <summary>
    /// The global variable for the exports of the entry point if a UMD bundle is loaded by a
    /// plain <c>&lt;script&gt;</c> (the <c>--global-name</c> option). It may be nested, e.g.
    /// <c>Acme.MyLib</c>. Empty (the default) derives it from the name of the file.
    /// </summary>
    public string GlobalName { get; init; } = "";

    /// <summary>
    /// The global variables in which a UMD bundle finds its externals, by their specifiers,
    /// e.g. <c>React</c> for <c>react</c> (the <c>--globals</c> option). Without an entry it
    /// is the one that is called like the specifier.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Globals { get; init; }

    /// <summary>
    /// The naming template for emitted JS/CSS bundles, with <c>[name]</c> and
    /// <c>[hash]</c> placeholders (the <c>--entry-names</c> option). The default
    /// <c>[name]</c> keeps the entry's own name. Including <c>[hash]</c> appends a
    /// content hash for cache-busting, e.g. <c>[name]-[hash]</c> →
    /// <c>app-1a2b3c.js</c>. The entry HTML document keeps its name regardless.
    /// </summary>
    public string EntryNames { get; init; } = "[name]";

    /// <summary>
    /// A base path/URL prepended to every reference to an emitted file — bundle
    /// chunks, assets, and the script/link/img targets in the HTML shell (the
    /// <c>--public-path</c> option). Empty keeps references document-relative.
    /// </summary>
    public string PublicPath { get; init; } = "";

    /// <summary>
    /// Arbitrary text placed on the very first line of each entry JS bundle,
    /// followed by a newline (the <c>--banner</c> option). Typically a
    /// license/copyright comment or a runtime pragma. Empty (the default) emits
    /// nothing. Entry bundles receive the banner; shared split chunks do not.
    /// </summary>
    public string Banner { get; init; } = "";

    /// <summary>
    /// When true, <c>&lt;link rel="modulepreload"&gt;</c> directives are emitted
    /// for shared JS bundles that entry scripts import. The browser fetches these
    /// early, before the module graph needs them. Defaults to <c>true</c>.
    /// Disabled with <c>--no-preload</c>.
    /// </summary>
    public bool EnableModulePreload { get; init; } = true;

    /// <summary>
    /// Maximum file size in bytes for assets to be inlined as data URIs instead
    /// of emitted as separate files. 0 (the default) disables inlining. When set
    /// (e.g. 4096), any asset file up to that size is embedded as a
    /// <c>data:…;base64,…</c> URI wherever it is referenced — in JS imports,
    /// CSS <c>url()</c> values, and HTML <c>src</c>/<c>href</c> attributes —
    /// saving a network roundtrip for small assets like icons, fonts, or tiny
    /// images.
    /// </summary>
    public int InlineLimit { get; init; } = 0;

    /// <summary>
    /// How third-party license/legal comments are handled (the <c>--licenses</c>
    /// option). <see cref="LicenseMode.Skip"/> (default) skips legal
    /// comments in each bundle's head; <see cref="LicenseMode.Preamble"/> /
    /// <see cref="LicenseMode.Json"/> / <see cref="LicenseMode.Spdx"/> emit a
    /// license manifest file instead.
    /// </summary>
    public LicenseMode Licenses { get; init; } = LicenseMode.Skip;

    /// <summary>
    /// When set, emits a build metafile JSON (esbuild-compatible) to the given
    /// path after bundling. The manifest contains inputs, outputs, byte sizes,
    /// dependency edges, and entry-point information for tooling and analysis.
    /// Null (the default) means no metafile is produced.
    /// </summary>
    public string? MetafilePath { get; init; }
}
