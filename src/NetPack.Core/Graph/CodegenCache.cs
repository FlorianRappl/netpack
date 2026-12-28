namespace NetPack.Graph;

using System.Collections.Concurrent;
using System.Threading;
using NetPack.Syntax.Ast;

/// <summary>
/// Stores lowered module bodies (post-JSX-lowering, post-import-rewriting), so
/// unchanged modules skip the Transpile traversal during warm rebuilds. Unchanged
/// refers to the module itself as well as to how it is linked to others, both of which
/// are part of the signature an entry is stored with. That includes module ids, so this
/// requires a stable <see cref="ModuleIdMap"/> to be of any use.
/// </summary>
public class CodegenCache
{
    private readonly ConcurrentDictionary<string, CodegenEntry> _entries = [];
    // Modules are processed in parallel.
    private int _hits;
    private int _misses;

    public int Hits => _hits;
    public int Misses => _misses;
    public int Count => _entries.Count;

    public CodegenEntry? Get(string filePath, string signature)
    {
        if (_entries.TryGetValue(filePath, out var entry) && entry.Signature == signature)
        {
            Interlocked.Increment(ref _hits);
            return entry;
        }

        Interlocked.Increment(ref _misses);
        return null;
    }

    public void Put(string filePath, string signature, List<Statement> body, string? factorySource)
    {
        _entries[filePath] = new CodegenEntry
        {
            Signature = signature,
            Body = body,
            FactorySource = factorySource,
        };
    }

    public void ResetCounters()
    {
        _hits = 0;
        _misses = 0;
    }
}

public class CodegenEntry
{
    public string Signature { get; init; } = "";
    public List<Statement> Body { get; init; } = [];
    public string? FactorySource { get; init; }
}
