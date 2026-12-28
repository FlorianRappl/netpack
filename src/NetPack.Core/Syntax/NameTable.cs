namespace NetPack.Syntax;

using System;

/// <summary>
/// Provides the names in source code as strings. A handful of names (and the keywords) make
/// up most of any code, and they are the same ones in all of the files. Without this each
/// occurrence would be a string of its own, which is about a third of what parsing allocates.
///
/// It is a cache of fixed size, where a new name takes the place of another one. There is
/// one for each thread. If a tokenizer moves to another thread it keeps the one it has,
/// which works as an entry does not change once it is visible.
/// </summary>
internal sealed class NameTable
{
    private const int Size = 4096; // a power of two
    private const int MaxLength = 40;

    [ThreadStatic]
    private static NameTable? _current;

    private readonly Entry?[] _entries = new Entry?[Size];

    public static NameTable Current => _current ??= new NameTable();

    /// <summary>A name along with the kind of token it stands for.</summary>
    public sealed record Entry(string Name, TokenKind Kind);

    public Entry Get(ReadOnlySpan<char> name)
    {
        if (name.Length > MaxLength)
        {
            return Create(name);
        }

        var hash = 0u;

        foreach (var c in name)
        {
            hash = (hash * 31) + c;
        }

        ref var entry = ref _entries[(hash ^ (hash >> 12)) & (Size - 1)];
        var known = entry;

        if (known is null || !name.SequenceEqual(known.Name))
        {
            entry = known = Create(name);
        }

        return known;
    }

    private static Entry Create(ReadOnlySpan<char> name)
    {
        var text = name.ToString();
        return new Entry(text, Keywords.Classify(text));
    }
}
