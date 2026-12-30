namespace NetPack.Config;

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// Base options shared by top-level presets and variants. Contains every field
/// except <see cref="PresetConfig.Variants"/> — so variants cannot recursively
/// define sub-variants.
/// </summary>
public class BasePresetConfig
{
    /// <summary>Other presets to compose in (by path or package reference), each
    /// applied after this one — i.e. this preset's own values take precedence.</summary>
    [JsonPropertyName("presets")]
    public List<string>? Presets { get; set; }

    /// <summary>Lifecycle hook name → hook entries (resolved and run via the Node
    /// bridge). Each entry is a module reference string, or an object that adds a
    /// <c>test</c> filter and/or <c>options</c> (see <see cref="HookEntry"/>).
    /// Multiple callbacks per hook; arrays merge across presets.</summary>
    [JsonPropertyName("hooks")]
    public Dictionary<string, List<HookEntry>>? Hooks { get; set; }

    /// <summary>The entry points, if there are none on the command line. They are relative to
    /// the working directory, just like there.</summary>
    [JsonPropertyName("entries")] public List<string>? Entries { get; set; }

    [JsonPropertyName("outdir")] public string? OutDir { get; set; }

    /// <summary>Takes the place of <see cref="OutDir"/>, i.e. there is only one of them.</summary>
    [JsonPropertyName("outfile")] public string? OutFile { get; set; }

    [JsonPropertyName("minify")] public bool? Minify { get; set; }

    /// <summary>A mode, or just <c>true</c> or <c>false</c>.</summary>
    [JsonPropertyName("sourcemap"), JsonConverter(typeof(SwitchOrTextConverter))] public string? SourceMap { get; set; }

    [JsonPropertyName("sourcesContent")] public bool? SourcesContent { get; set; }

    [JsonPropertyName("clean")] public bool? Clean { get; set; }

    [JsonPropertyName("external")] public List<string>? External { get; set; }

    [JsonPropertyName("shared")] public List<string>? Shared { get; set; }

    [JsonPropertyName("format")] public string? Format { get; set; }

    [JsonPropertyName("globalName")] public string? GlobalName { get; set; }

    [JsonPropertyName("globals")] public Dictionary<string, string>? Globals { get; set; }

    [JsonPropertyName("platform")] public string? Platform { get; set; }

    [JsonPropertyName("define")] public Dictionary<string, string>? Define { get; set; }

    [JsonPropertyName("alias")] public Dictionary<string, string>? Alias { get; set; }

    [JsonPropertyName("provide")] public Dictionary<string, string>? Provide { get; set; }

    [JsonPropertyName("drop")] public List<string>? Drop { get; set; }
    [JsonPropertyName("hydratable")] public bool? Hydratable { get; set; }

    [JsonPropertyName("frameworks")] public Dictionary<string, FrameworkConfig>? Frameworks { get; set; }

    [JsonPropertyName("loader")] public Dictionary<string, string>? Loader { get; set; }

    [JsonPropertyName("entryNames")] public string? EntryNames { get; set; }

    [JsonPropertyName("publicPath")] public string? PublicPath { get; set; }

    [JsonPropertyName("conditions")] public List<string>? Conditions { get; set; }

    [JsonPropertyName("packages")] public string? Packages { get; set; }

    [JsonPropertyName("target")] public List<string>? Target { get; set; }
    [JsonPropertyName("banner")] public string? Banner { get; set; }

    [JsonPropertyName("licenses")] public string? Licenses { get; set; }

    [JsonPropertyName("css")] public string? Css { get; set; }

    [JsonPropertyName("proxy")] public Dictionary<string, string>? Proxy { get; set; }

    [JsonPropertyName("port")] public int? Port { get; set; }

    [JsonPropertyName("host")] public string? Host { get; set; }

    [JsonPropertyName("certfile")] public string? CertFile { get; set; }

    [JsonPropertyName("keyfile")] public string? KeyFile { get; set; }

    [JsonPropertyName("splitChunks")] public SplitChunksConfig? SplitChunks { get; set; }
}

/// <summary>
/// A netpack <b>preset</b>: a transportable JSON(C) bundle of CLI options, plus
/// optional composition (<see cref="BasePresetConfig.Presets"/>) and lifecycle
/// <see cref="BasePresetConfig.Hooks"/>.
///
/// Every option field is <b>nullable</b> so "unset" is distinguishable from "set
/// to its default" — presets resolve <i>first-write-wins</i> across the chain
/// (see <see cref="NetPack.Config.Presets"/>). A preset is just convenience for
/// the CLI flags, except <see cref="BasePresetConfig.Hooks"/>, which are only
/// expressible here.
/// </summary>
public sealed class PresetConfig : BasePresetConfig
{
    /// <summary>
    /// Named variants that override base options for multi-build scenarios.
    /// Each variant is a <see cref="BasePresetConfig"/> so it cannot define its
    /// own sub-variants.
    /// </summary>
    [JsonPropertyName("variants")]
    public Dictionary<string, BasePresetConfig>? Variants { get; set; }
}

/// <summary>
/// Reads an option that is a switch, but also accepts further values. Either way it is what
/// would be written behind the <c>=</c> on the command line.
/// </summary>
internal sealed class SwitchOrTextConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, System.Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        JsonTokenType.String => reader.GetString(),
        _ => throw new JsonException(),
    };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (bool.TryParse(value, out var isOn))
        {
            writer.WriteBooleanValue(isOn);
        }
        else
        {
            writer.WriteStringValue(value);
        }
    }
}

/// <summary>The outcome of resolving a preset chain.</summary>
public sealed class ResolvedPresets
{
    public ResolvedPresets(
        PresetConfig options,
        IReadOnlyDictionary<string, IReadOnlyList<NetPack.Plugins.HookBinding>> hooks,
        IReadOnlyList<string> sources)
    {
        Options = options;
        Hooks = hooks;
        Sources = sources;
    }

    /// <summary>The merged options (first-write-wins across the resolved chain).</summary>
    public PresetConfig Options { get; }

    /// <summary>Hook name → resolved hook bindings (module path plus its optional
    /// <c>test</c>/<c>options</c>), in execution order (base presets first),
    /// deduplicated by module + test + options.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<NetPack.Plugins.HookBinding>> Hooks { get; }

    /// <summary>Every resolved preset file, in option-precedence order (highest
    /// first). Useful for diagnostics and change-watching.</summary>
    public IReadOnlyList<string> Sources { get; }
}

/// <summary>
/// Source-generated JSON context for <see cref="PresetConfig"/> and
/// <see cref="BasePresetConfig"/>. Configured for JSONC — comments and trailing
/// commas are tolerated, since preset files are hand-authored — and kept separate
/// from the main context so those lenient options don't leak into the bundler's
/// other JSON handling.
/// </summary>
[JsonSourceGenerationOptions(
    AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PresetConfig))]
[JsonSerializable(typeof(BasePresetConfig))]
[JsonSerializable(typeof(HookEntry))]
[JsonSerializable(typeof(List<HookEntry>))]
[JsonSerializable(typeof(Dictionary<string, List<HookEntry>>))]
[JsonSerializable(typeof(Dictionary<string, FrameworkConfig>))]
[JsonSerializable(typeof(SplitChunksConfig))]
[JsonSerializable(typeof(CacheGroupConfig))]
internal partial class ConfigSourceGenerationContext : JsonSerializerContext
{
}
