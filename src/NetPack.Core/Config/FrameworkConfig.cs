namespace NetPack.Config;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// Overrides how netpack recognizes what belongs to a framework. Either it is not looked for
/// at all (<c>false</c>), or only certain files belong to it (<c>{ "include": "src/solid/" }</c>).
/// Without an entry everything is recognized automatically.
/// </summary>
[JsonConverter(typeof(FrameworkConfigConverter))]
public sealed class FrameworkConfig
{
    /// <summary>The names of all frameworks.</summary>
    public static IReadOnlyList<string> Names { get; } = ["angular", "astro", "solid", "svelte", "vue"];

    /// <summary>The framework is not used, whatever the project looks like.</summary>
    public static FrameworkConfig Off { get; } = new(null);

    private FrameworkConfig(IReadOnlyList<string>? include) => Include = include;

    /// <summary>The files and folders that belong to the framework, or null if it is off.</summary>
    public IReadOnlyList<string>? Include { get; }

    /// <summary>Uses the framework for the given files and folders of the project, no matter
    /// what else is installed.</summary>
    /// <param name="include">Paths or patterns such as <c>src/**/*.solid.tsx</c>, relative to
    /// the folder of the <c>package.json</c>.</param>
    public static FrameworkConfig For(params string[] include)
        => include.Length > 0 && !include.Any(string.IsNullOrWhiteSpace)
            ? new([.. include])
            : throw new ArgumentException("There has to be at least one file or folder.", nameof(include));

    /// <exception cref="InvalidOperationException">There is an entry that has no meaning.</exception>
    internal static IReadOnlyDictionary<string, FrameworkConfig> Check(IReadOnlyDictionary<string, FrameworkConfig>? frameworks)
    {
        foreach (var (name, config) in frameworks ?? new Dictionary<string, FrameworkConfig>())
        {
            if (!Names.Contains(name))
            {
                throw new InvalidOperationException($"Unknown framework '{name}'. Available: {string.Join(", ", Names)}.");
            }

            // For all others the files already tell what they are.
            if (config.Include is not null && name != "solid")
            {
                throw new InvalidOperationException($"The framework '{name}' can only be turned off. Selecting files is only possible for solid.");
            }
        }

        return frameworks ?? new Dictionary<string, FrameworkConfig>();
    }
}

/// <summary>Reads what is described at <see cref="FrameworkConfig"/>. Hand-written so it stays
/// AoT-safe, and to refuse everything that would have no effect.</summary>
internal sealed class FrameworkConfigConverter : JsonConverter<FrameworkConfig>
{
    private const string Expected = "A framework is either false or an object with \"include\", which is a path or an array of paths.";

    public override FrameworkConfig Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var element = document.RootElement;

        if (element.ValueKind == JsonValueKind.False)
        {
            return FrameworkConfig.Off;
        }

        if (element.ValueKind != JsonValueKind.Object || element.EnumerateObject().Any(m => m.Name != "include") || !element.TryGetProperty("include", out var include))
        {
            throw new JsonException(Expected);
        }

        var values = include.ValueKind == JsonValueKind.Array ? include.EnumerateArray().ToList() : [include];

        if (values.Count == 0 || values.Any(m => m.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(m.GetString())))
        {
            throw new JsonException(Expected);
        }

        return FrameworkConfig.For([.. values.Select(m => m.GetString()!)]);
    }

    public override void Write(Utf8JsonWriter writer, FrameworkConfig value, JsonSerializerOptions options)
    {
        if (value.Include is null)
        {
            writer.WriteBooleanValue(false);
            return;
        }

        writer.WriteStartObject();
        writer.WriteStartArray("include");

        foreach (var path in value.Include)
        {
            writer.WriteStringValue(path);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
