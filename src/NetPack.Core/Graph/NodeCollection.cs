namespace NetPack.Graph;

using System.Collections;
using System.Collections.Generic;

/// <summary>
/// The nodes another one refers to. They are added from many threads while the graph is
/// built, but there are two of these collections for each module and most of them have only
/// a few items or none. So all of it is in a single array, which is not even there for an
/// empty one.
///
/// Looking at the items does not lock: they are never moved or removed, thus what has been
/// there at the beginning is what is enumerated.
/// </summary>
public sealed class NodeCollection : IReadOnlyCollection<Node>
{
    private readonly object _sync = new();
    private Node[] _items = [];
    private int _count;

    /// <summary>The number of nodes added so far.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>Adds a node, which may be in here already.</summary>
    public void Add(Node node)
    {
        lock (_sync)
        {
            if (_count == _items.Length)
            {
                var items = new Node[_count == 0 ? 4 : _count * 2];
                Array.Copy(_items, items, _count);
                Volatile.Write(ref _items, items);
            }

            _items[_count] = node;
            // Whoever sees the new count has to see the array with the item, too.
            Volatile.Write(ref _count, _count + 1);
        }
    }

    public Enumerator GetEnumerator()
    {
        var count = Count;
        return new Enumerator(Volatile.Read(ref _items), count);
    }

    IEnumerator<Node> IEnumerable<Node>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public struct Enumerator : IEnumerator<Node>
    {
        private readonly Node[] _items;
        private readonly int _count;
        private int _index;

        internal Enumerator(Node[] items, int count)
        {
            _items = items;
            _count = count;
            _index = -1;
        }

        public readonly Node Current => _items[_index];

        readonly object IEnumerator.Current => Current;

        public bool MoveNext() => ++_index < _count;

        public void Reset() => _index = -1;

        public readonly void Dispose()
        {
        }
    }
}
