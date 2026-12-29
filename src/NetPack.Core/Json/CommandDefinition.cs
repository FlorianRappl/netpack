namespace NetPack.Json;

using System.Text.Json.Serialization;

public sealed class CommandDefinition
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("args")]
    public List<string>? Args { get; set; }
}

public sealed class SassCommandResult
{
    [JsonPropertyName("css")]
    public string? Css { get; set; }

    /// <summary>The files that were read, i.e. have an influence on the result.</summary>
    [JsonPropertyName("files")]
    public List<string>? Files { get; set; }

    /// <summary>Whether the stylesheet could not be compiled.</summary>
    [JsonPropertyName("failed")]
    public bool Failed { get; set; }
}

public sealed class SvelteCommandResult
{
    /// <summary>The compiled ES module for the component.</summary>
    [JsonPropertyName("js")]
    public string? Js { get; set; }

    /// <summary>Extracted CSS, when not injected by the compiled JS.</summary>
    [JsonPropertyName("css")]
    public string? Css { get; set; }

    /// <summary>What a preprocessor has read in addition to the component.</summary>
    [JsonPropertyName("files")]
    public List<string>? Files { get; set; }
}

public sealed class SolidCommandResult
{
    /// <summary>The JSX source compiled by babel-preset-solid (dom-expressions).</summary>
    [JsonPropertyName("js")]
    public string? Js { get; set; }
}

public sealed class AngularCommandResult
{
    /// <summary>The TypeScript source, prepared for the compiler that runs in the browser.</summary>
    [JsonPropertyName("js")]
    public string? Js { get; set; }

    /// <summary>What cannot be compiled.</summary>
    [JsonPropertyName("errors")]
    public List<AngularCommandError>? Errors { get; set; }
}

public sealed class AngularCommandError
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("line")]
    public int Line { get; set; }

    [JsonPropertyName("column")]
    public int Column { get; set; }
}
