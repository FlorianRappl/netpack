namespace NetPack.Graph;

using System.Collections.Concurrent;
using System.Threading;

/// <summary>
/// Stores the rendered bytes of each bundle, so unchanged chunks skip the entire render
/// pipeline (printing, formatting) during warm rebuilds. An entry is only valid for the
/// signature it was stored with, which stands for everything the output depends on. Just
/// the latest one is kept, as a watcher may run for days.
/// </summary>
public class RenderCache
{
    private readonly ConcurrentDictionary<string, (string Signature, byte[] Bytes)> _entries = [];
    // Modules are processed in parallel.
    private int _hits;
    private int _misses;

    public int Hits => _hits;
    public int Misses => _misses;
    public int Count => _entries.Count;

    public byte[]? Get(string bundle, string signature)
    {
        if (_entries.TryGetValue(bundle, out var entry) && entry.Signature == signature)
        {
            Interlocked.Increment(ref _hits);
            return entry.Bytes;
        }

        Interlocked.Increment(ref _misses);
        return null;
    }

    public void Put(string bundle, string signature, byte[] bytes)
    {
        _entries[bundle] = (signature, bytes);
    }

    public void ResetCounters()
    {
        _hits = 0;
        _misses = 0;
    }
}
