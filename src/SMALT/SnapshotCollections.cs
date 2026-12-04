using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace SMALT
{
    /// <summary>
    /// A read-only snapshot dictionary over private copied storage (docs/design/api-decision.md §4,
    /// decision c). Implements only <see cref="IReadOnlyDictionary{TKey, TValue}"/> and the
    /// enumeration interfaces it inherits: no generic or non-generic mutable interface
    /// (<c>IDictionary</c>, <c>ICollection</c>, …) is implemented, so there is no <c>SyncRoot</c>
    /// and no cast path to the backing dictionary. The BCL <c>ReadOnlyDictionary</c> is deliberately
    /// not used: its non-generic <c>ICollection.SyncRoot</c> — and its key/value views — return the
    /// actual backing dictionary, which a consumer could cast and mutate.
    /// </summary>
    internal sealed class SnapshotDictionary<TKey, TValue> : IReadOnlyDictionary<TKey, TValue>
        where TKey : notnull
    {
        private readonly Dictionary<TKey, TValue> _entries;

        internal SnapshotDictionary(Dictionary<TKey, TValue> entries)
        {
            _entries = entries;
        }

        public int Count => _entries.Count;

        public TValue this[TKey key] => _entries[key];

        // The key/value views are wrapped too: the dictionary's own KeyCollection/ValueCollection
        // implement ICollection, whose SyncRoot would re-expose the backing dictionary.
        public IEnumerable<TKey> Keys => new SnapshotEnumerable<TKey>(_entries.Keys);

        public IEnumerable<TValue> Values => new SnapshotEnumerable<TValue>(_entries.Values);

        public bool ContainsKey(TKey key) => _entries.ContainsKey(key);

        public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value) => _entries.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => _entries.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>
    /// A read-only snapshot list over private copied storage (docs/design/api-decision.md §4,
    /// decision c). Implements only <see cref="IReadOnlyList{T}"/> and the enumeration interfaces
    /// it inherits; no mutable interface is implemented, so there is no <c>SyncRoot</c> and no cast
    /// path to the backing list. The BCL <c>ReadOnlyCollection</c> is deliberately not used: its
    /// non-generic <c>ICollection.SyncRoot</c> returns the actual backing list, which a consumer
    /// could cast and mutate.
    /// </summary>
    internal sealed class SnapshotList<T> : IReadOnlyList<T>
    {
        private readonly List<T> _items;

        internal SnapshotList(List<T> items)
        {
            _items = items;
        }

        public int Count => _items.Count;

        public T this[int index] => _items[index];

        public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>
    /// An enumerable-only view over a snapshot collection's keys or values. Implements just
    /// <see cref="IEnumerable{T}"/> (and non-generic <see cref="IEnumerable"/>), so no
    /// <c>ICollection</c>/<c>SyncRoot</c> surface is reachable through the view.
    /// </summary>
    internal sealed class SnapshotEnumerable<T> : IEnumerable<T>
    {
        private readonly IEnumerable<T> _source;

        internal SnapshotEnumerable(IEnumerable<T> source)
        {
            _source = source;
        }

        public IEnumerator<T> GetEnumerator() => _source.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
