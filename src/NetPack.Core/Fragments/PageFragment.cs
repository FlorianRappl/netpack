namespace NetPack.Fragments;

using NetPack.Graph;
using NetPack.Graph.Astro;

/// <summary>
/// A page that was rendered at build time. Its markup is final (a component may even depend on
/// its comments), so it stays a text. Only the placeholders have to be replaced by the location
/// of the files.
/// </summary>
internal sealed record PageFragment(string Html, IReadOnlyDictionary<AstroToken, Node> Replacements, Node? Styles);
