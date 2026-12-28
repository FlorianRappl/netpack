namespace NetPack.Graph.Writers;

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using NetPack.Graph.Bundles;

/// <summary>
/// Puts content hashes in the names of the bundles. The difficulty is that a bundle
/// contains the names of the ones it refers to, so the content is not known without the
/// names and vice versa. References may even go both ways.
///
/// Therefore, everything is rendered with placeholders at first. A placeholder is as long
/// as the hash it stands for, which means that the positions in a source map stay valid.
/// The hash covers the bundle as well as all bundles it refers to, directly or indirectly.
/// Otherwise its name would stay the same although what it refers to has got a new name,
/// i.e. a browser would keep a bundle that asks for files that are gone.
/// </summary>
internal static partial class HashedNames
{
    private const int Length = 6;

    public sealed record Output(byte[] Content, byte[]? SourceMap);

    /// <summary>Renders all bundles but the pages, which are what is requested by name, and
    /// assigns their final names.</summary>
    public static async Task<IReadOnlyDictionary<Bundle, Output>> Render(IEnumerable<Bundle> bundles, OutputOptions options)
    {
        var all = bundles.Where(m => m.Type != ".html").OrderBy(m => m.Name, StringComparer.Ordinal).ToArray();
        var texts = new ConcurrentDictionary<Bundle, (string Content, string? SourceMap)>();

        for (var i = 0; i < all.Length; i++)
        {
            all[i].AssignOutputName(options.EntryNames, GetPlaceholder(i));
        }

        await Parallel.ForEachAsync(all, async (bundle, ct) =>
        {
            using var buffer = new MemoryStream();
            using var src = await bundle.CreateStream(options);
            await src.CopyToAsync(buffer, ct);
            texts[bundle] = (Decode(buffer.ToArray()), bundle.SourceMap is { } map ? Decode(map) : null);
        });

        var hashes = new string[all.Length];
        var own = new string[all.Length];
        var references = new int[all.Length][];

        for (var i = 0; i < all.Length; i++)
        {
            var content = texts[all[i]].Content;
            // The number of another bundle says nothing about it.
            own[i] = Hash.OfContent(all[i].BaseName, Replace(content, index => all[index].BaseName));
            references[i] = Placeholder().Matches(content).Select(GetIndex).Where(m => m < all.Length).Distinct().ToArray();
        }

        for (var i = 0; i < all.Length; i++)
        {
            hashes[i] = Hash.Short(string.Join('\n', GetReachable(i, references).Select(m => own[m]).Prepend(own[i])), Length);
        }

        for (var i = 0; i < all.Length; i++)
        {
            all[i].AssignOutputName(options.EntryNames, hashes[i]);
        }

        return texts.ToDictionary(m => m.Key, m => new Output(
            Encoding.UTF8.GetBytes(Replace(m.Value.Content, index => hashes[index])),
            m.Value.SourceMap is { } map ? Encoding.UTF8.GetBytes(Replace(map, index => hashes[index])) : null));

        string Replace(string text, Func<int, string> replacement)
            => Placeholder().Replace(text, match => GetIndex(match) is var index && index < all.Length ? replacement(index) : match.Value);
    }

    private static IEnumerable<int> GetReachable(int start, int[][] references)
    {
        var seen = new HashSet<int> { start };
        var pending = new Stack<int>(seen);

        while (pending.TryPop(out var current))
        {
            foreach (var next in references[current])
            {
                if (seen.Add(next))
                {
                    pending.Push(next);
                }
            }
        }

        return seen.Order();
    }

    // Code points without a meaning, so they do not occur anywhere else. Four of them
    // number the bundles.
    private static string GetPlaceholder(int index)
        => string.Create(Length, index, static (span, value) =>
        {
            span[0] = '\uE0FE';
            span[^1] = '\uE0FF';

            for (var i = Length - 2; i > 0; i--, value /= 10)
            {
                span[i] = (char)('\uE0F0' + value % 10);
            }
        });

    private static int GetIndex(Match match)
        => match.Groups[1].Value.Aggregate(0, (value, c) => value * 10 + (c - '\uE0F0'));

    private static string Decode(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    [GeneratedRegex("\uE0FE([\uE0F0-\uE0F9]{4})\uE0FF")]
    private static partial Regex Placeholder();
}
