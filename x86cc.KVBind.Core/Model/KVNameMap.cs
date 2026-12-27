using System;
using System.Collections.Generic;

namespace x86cc.KVBind.Core.Model;

/// <summary>
/// A small map from name to item. Most nodes of the store hold a handful of fields and children, for which a
/// plain list is both smaller and faster than a dictionary; a map that grows past <see cref="MaxListSize"/>
/// becomes a dictionary and stays one. A mutable struct, so that it adds no object of its own: keep it in a field.
/// </summary>
internal struct KVNameMap<T>
    where T : class
{
    internal const int MaxListSize = 16;

    // Null when empty, else an Entry[] (of which count are used) or a Dictionary<string, T>.
    private object? store;
    private int count;

    public readonly int Count => this.store is Dictionary<string, T> large ? large.Count : this.count;

    public readonly KVNameMap<T> Copy() => new()
    {
        store = this.store switch
        {
            Entry[] entries => entries.AsSpan(0, this.count).ToArray(),
            Dictionary<string, T> large => new Dictionary<string, T>(large, StringComparer.Ordinal),
            _ => null,
        },
        count = this.count,
    };

    public readonly T? Find(ReadOnlySpan<char> name)
    {
        if (this.store is Entry[] entries)
        {
            var index = IndexOf(entries.AsSpan(0, this.count), name);
            return index < 0 ? null : entries[index].Item;
        }

        return this.store is Dictionary<string, T> large && large.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var item)
            ? item
            : null;
    }

    /// <summary>Sets an item and returns the one it replaces, if any.</summary>
    public T? Set(ReadOnlySpan<char> name, T item)
    {
        if (this.store is Dictionary<string, T> large)
        {
            var lookup = large.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(name, out var replaced))
            {
                lookup[name] = item;
                return replaced;
            }

            large.Add(KVFieldNames.Get(name), item);
            return null;
        }

        var entries = (Entry[]?)this.store ?? [];
        var index = IndexOf(entries.AsSpan(0, this.count), name);
        if (index >= 0)
        {
            var replaced = entries[index].Item;
            entries[index].Item = item;
            return replaced;
        }

        if (this.count == MaxListSize)
        {
            large = new Dictionary<string, T>(MaxListSize * 2, StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                large.Add(entry.Name, entry.Item);
            }

            large.Add(KVFieldNames.Get(name), item);
            this.store = large;
            this.count = 0;
            return null;
        }

        if (this.count == entries.Length)
        {
            Array.Resize(ref entries, Math.Min(MaxListSize, this.count + Math.Max(1, this.count / 2)));
            this.store = entries;
        }

        entries[this.count++] = new Entry(KVFieldNames.Get(name), item);
        return null;
    }

    public void Remove(ReadOnlySpan<char> name)
    {
        if (this.store is Dictionary<string, T> large)
        {
            large.GetAlternateLookup<ReadOnlySpan<char>>().Remove(name);
            return;
        }

        if (this.store is Entry[] entries && IndexOf(entries.AsSpan(0, this.count), name) is var index and >= 0)
        {
            this.count--;
            Array.Copy(entries, index + 1, entries, index, this.count - index);
            entries[this.count] = default;
        }
    }

    public readonly Enumerator GetEnumerator() => new(this.store, this.count);

    private static int IndexOf(ReadOnlySpan<Entry> entries, ReadOnlySpan<char> name)
    {
        for (var i = 0; i < entries.Length; i++)
        {
            if (name.SequenceEqual(entries[i].Name))
            {
                return i;
            }
        }

        return -1;
    }

    public struct Enumerator
    {
        private readonly Entry[]? entries;
        private readonly int count;
        private int index = -1;
        private Dictionary<string, T>.Enumerator large;

        internal Enumerator(object? store, int count)
        {
            this.entries = store as Entry[];
            this.count = count;
            this.large = store is Dictionary<string, T> dictionary ? dictionary.GetEnumerator() : default;
            this.IsLarge = store is Dictionary<string, T>;
        }

        public readonly Entry Current => this.IsLarge ? new Entry(this.large.Current.Key, this.large.Current.Value) : this.entries![this.index];

        private bool IsLarge { get; }

        public bool MoveNext() => this.IsLarge ? this.large.MoveNext() : ++this.index < this.count;
    }

    internal struct Entry(string name, T item)
    {
        public string Name = name;
        public T Item = item;
    }
}
