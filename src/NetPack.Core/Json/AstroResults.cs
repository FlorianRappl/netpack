namespace NetPack.Json;

using System.Text.Json.Serialization;

/// <summary>What the Node part of an Astro site has to know, see <c>host.mjs</c>.</summary>
internal sealed class AstroSettings
{
    [JsonPropertyName("root")]
    public required string Root { get; init; }

    /// <summary>The directory with the pages and usually all other sources.</summary>
    [JsonPropertyName("source")]
    public required string Source { get; init; }

    /// <summary>The bundled configuration, if there is one.</summary>
    [JsonPropertyName("config")]
    public string? Config { get; init; }

    [JsonPropertyName("mode")]
    public required string Mode { get; init; }

    [JsonPropertyName("isDevelopment")]
    public bool IsDevelopment { get; init; }

    /// <summary>The extensions of the images that can be converted.</summary>
    [JsonPropertyName("imageTypes")]
    public required List<string> ImageTypes { get; init; }
}

/// <summary>The common part of all responses.</summary>
internal abstract class AstroResult
{
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("stack")]
    public string? Stack { get; set; }
}

internal sealed class AstroConfigResult : AstroResult
{
    [JsonPropertyName("site")]
    public string? Site { get; set; }

    [JsonPropertyName("base")]
    public string? Base { get; set; }

    [JsonPropertyName("compress")]
    public bool IsCompressing { get; set; }

    [JsonPropertyName("publicDirectory")]
    public string? PublicDirectory { get; set; }

    /// <summary>The root without any links in its path, as in the stack of an error.</summary>
    [JsonPropertyName("actualRoot")]
    public string? ActualRoot { get; set; }

    /// <summary>The same for the directory with the code to run.</summary>
    [JsonPropertyName("actualWorkDirectory")]
    public string? ActualWorkDirectory { get; set; }

    /// <summary>What is configured, but not supported.</summary>
    [JsonPropertyName("ignored")]
    public List<string>? Ignored { get; set; }
}

internal sealed class AstroMarkdownResult : AstroResult
{
    [JsonPropertyName("js")]
    public string? Js { get; set; }

    [JsonPropertyName("files")]
    public List<string>? Files { get; set; }
}

internal sealed class AstroImageResult : AstroResult
{
    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("format")]
    public string? Format { get; set; }
}

/// <summary>A file that is the result of a page or an endpoint.</summary>
internal sealed class AstroOutputFile
{
    /// <summary>The path within the output directory.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>The source file, relative to the directory with the pages.</summary>
    [JsonPropertyName("route")]
    public string Route { get; set; } = "";

    [JsonPropertyName("html")]
    public string? Html { get; set; }

    /// <summary>The content in base64 if it is not a page.</summary>
    [JsonPropertyName("body")]
    public string? Body { get; set; }

    /// <summary>Whether the page is only a part of others, which have the styles.</summary>
    [JsonPropertyName("isPartial")]
    public bool IsPartial { get; set; }
}

internal sealed class AstroPageError
{
    [JsonPropertyName("route")]
    public string? Route { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("stack")]
    public string? Stack { get; set; }
}

internal sealed class AstroRenderResult : AstroResult
{
    [JsonPropertyName("files")]
    public List<AstroOutputFile> Files { get; set; } = [];

    [JsonPropertyName("errors")]
    public List<AstroPageError> Errors { get; set; } = [];

    /// <summary>The placeholders of the used islands along with the name of their framework.</summary>
    [JsonPropertyName("islands")]
    public Dictionary<string, string> Islands { get; set; } = [];

    /// <summary>Pages that can only be rendered on demand.</summary>
    [JsonPropertyName("skipped")]
    public List<string> Skipped { get; set; } = [];

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = [];

    [JsonPropertyName("watchedFiles")]
    public List<string> WatchedFiles { get; set; } = [];

    [JsonPropertyName("watchedDirectories")]
    public List<string> WatchedDirectories { get; set; } = [];
}
