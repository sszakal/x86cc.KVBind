using System;
using System.Collections.Generic;

namespace x86cc.KVBind.Core.Model;

/// <summary>
/// The values stored directly under one parent path, by field name. Most parents hold a handful of fields, for
/// which a plain list is both smaller and faster than a dictionary; one that grows past
/// <see cref="MaxListSize"/> becomes a dictionary and stays one.
/// </summary>
internal sealed class KVFieldMap
{
    internal const int MaxListSize = 16;

    private Entry[] entries;
    private int count;
    private Dictionary<string, KVValue>? large;

    public KVFieldMap() => this.entries = [];

    private KVFieldMap(KVFieldMap source)
    {
        this.entries = source.large is null ? source.entries.AsSpan(0, source.count).ToArray() : [];
        this.count = source.count;
        this.large = source.large is null ? null : new Dictionary<string, KVValue>(source.large, StringComparer.Ordinal);
    }

    // The fields: in one of these two, the other is empty.
    public ReadOnlySpan<Entry> Small => this.entries.AsSpan(0, this.count);

    public Dictionary<string, KVValue>? Large => this.large;

    public int Count => this.large?.Count ?? this.count;

    // Set once copies of the owning dictionary share this map: whoever writes next copies it first.
    public bool IsShared { get; private set; }

    public void Share()
    {
        if (!this.IsShared) this.IsShared = true;
    }

    public KVFieldMap Copy() => new(this);

    public bool TryGetValue(ReadOnlySpan<char> field, out KVValue? value)
    {
        if (this.large is not null)
        {
            return this.large.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(field, out value);
        }

        var index = this.IndexOf(field);
        value = index < 0 ? null : this.entries[index].Value;
        return index >= 0;
    }

    /// <summary>Sets a field; true when it was not there before.</summary>
    public bool Set(ReadOnlySpan<char> field, KVValue value)
    {
        if (this.large is not null)
        {
            var before = this.large.Count;
            var lookup = this.large.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.ContainsKey(field))
            {
                lookup[field] = value;
            }
            else
            {
                this.large.Add(KVFieldNames.Get(field, value), value);
            }

            return this.large.Count != before;
        }

        var index = this.IndexOf(field);
        if (index >= 0)
        {
            this.entries[index].Value = value;
            return false;
        }

        var name = KVFieldNames.Get(field, value);
        if (this.count == MaxListSize)
        {
            this.large = new Dictionary<string, KVValue>(MaxListSize * 2, StringComparer.Ordinal);
            foreach (var entry in this.entries)
            {
                this.large.Add(entry.Name, entry.Value);
            }

            this.large.Add(name, value);
            this.entries = [];
            this.count = 0;
            return true;
        }

        if (this.count == this.entries.Length)
        {
            Array.Resize(ref this.entries, Math.Min(MaxListSize, this.count + Math.Max(2, this.count / 2)));
        }

        this.entries[this.count++] = new Entry { Name = name, Value = value };
        return true;
    }

    public bool Remove(ReadOnlySpan<char> field)
    {
        if (this.large is not null)
        {
            return this.large.GetAlternateLookup<ReadOnlySpan<char>>().Remove(field);
        }

        var index = this.IndexOf(field);
        if (index < 0)
        {
            return false;
        }

        this.count--;
        Array.Copy(this.entries, index + 1, this.entries, index, this.count - index);
        this.entries[this.count] = default;
        return true;
    }

    public IEnumerable<KeyValuePair<string, KVValue>> Enumerate()
    {
        if (this.large is not null)
        {
            foreach (var entry in this.large)
            {
                yield return entry;
            }

            yield break;
        }

        for (var i = 0; i < this.count; i++)
        {
            yield return new KeyValuePair<string, KVValue>(this.entries[i].Name, this.entries[i].Value);
        }
    }

    private int IndexOf(ReadOnlySpan<char> field)
    {
        var used = this.entries.AsSpan(0, this.count);
        for (var i = 0; i < used.Length; i++)
        {
            if (field.SequenceEqual(used[i].Name))
            {
                return i;
            }
        }

        return -1;
    }

    internal struct Entry
    {
        public string Name;
        public KVValue Value;
    }
}
