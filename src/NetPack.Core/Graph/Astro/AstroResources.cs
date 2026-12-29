namespace NetPack.Graph.Astro;

using System;
using System.Collections.Concurrent;
using System.IO;

/// <summary>
/// The JavaScript modules that make up the runtime for <c>.astro</c> files. They are part of
/// netpack, as they belong to the code that <see cref="AstroSfc"/> generates.
/// </summary>
internal static class AstroResources
{
    private const string Prefix = "netpack:astro";

    private static readonly ConcurrentDictionary<string, string> _files = [];

    /// <summary>Provides the content of an embedded file.</summary>
    public static string Read(string fileName) => _files.GetOrAdd(fileName, static name =>
    {
        using var stream = typeof(AstroResources).Assembly.GetManifestResourceStream($"NetPack.astro.{name}")
            ?? throw new InvalidOperationException($"The resource '{name}' does not exist.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    /// <summary>
    /// Finds the file behind a module of the runtime. Those with a name of Astro are only
    /// available to a site, as there is nobody else to provide the files they are about.
    /// </summary>
    public static string? Find(string specifier, bool isSite) => specifier switch
    {
        Prefix => "runtime.js",
        "astro:content" when isSite => "content.js",
        "astro:assets" when isSite => "assets.js",
        "astro:transitions" when isSite => "transitions.js",
        "astro/loaders" when isSite => "loaders.js",
        "astro/config" when isSite => "config.js",
        _ when specifier.StartsWith($"{Prefix}/", StringComparison.Ordinal) => $"{specifier[(Prefix.Length + 1)..]}.js",
        _ => null,
    };
}
