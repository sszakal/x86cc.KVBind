using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace x86cc.KVBind.Core.Model;

/// <summary>
/// The path-keyed store: to its users a flat dictionary from canonical path (<c>Items/i1/Name</c>) to value,
/// always ordinal. In memory it has two levels, the parent path (<c>Items/i1</c>) and the fields under it, so a
/// parent's path is held once instead of being repeated in the key of each of its fields.
/// </summary>
/// <remarks>
/// Enumerating it creates the path strings; to search a subtree use <see cref="KeysUnder"/>,
/// <see cref="ContainsUnder"/> or <see cref="RemoveUnder"/>, which only look at the parents.
/// </remarks>
[JsonConverter(typeof(KVDictionaryJsonConverter))]
public sealed class KVDictionary : IDictionary<string, KVValue>, IReadOnlyDictionary<string, KVValue>
{
    private readonly Dictionary<string, KVFieldMap> parents;

    public KVDictionary() => this.parents = new Dictionary<string, KVFieldMap>(StringComparer.Ordinal);

    public KVDictionary(IEnumerable<KeyValuePair<string, KVValue>> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source is KVDictionary other)
        {
            // Copies share the field maps until one of them writes.
            foreach (var fields in other.parents.Values)
            {
                fields.Share();
            }

            this.parents = new Dictionary<string, KVFieldMap>(other.parents, StringComparer.Ordinal);
            this.Count = other.Count;
            return;
        }

        this.parents = new Dictionary<string, KVFieldMap>(StringComparer.Ordinal);
        foreach (var (path, value) in source)
        {
            this.Add(path, value);
        }
    }

    public int Count { get; private set; }

    public IEnumerable<string> Keys => this.Select(entry => entry.Key);

    public IEnumerable<KVValue> Values => this.parents.Values.SelectMany(fields => fields.Enumerate()).Select(entry => entry.Value);

    ICollection<string> IDictionary<string, KVValue>.Keys => [.. this.Keys];

    ICollection<KVValue> IDictionary<string, KVValue>.Values => [.. this.Values];

    bool ICollection<KeyValuePair<string, KVValue>>.IsReadOnly => false;

    public KVValue this[string key]
    {
        get => this.TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"The path '{key}' holds no value.");
        set
        {
            ArgumentNullException.ThrowIfNull(key);
            this.Set(key.AsSpan(), value);
        }
    }

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out KVValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        return this.TryGetValue(key.AsSpan(), out value);
    }

    public bool TryGetValue(ReadOnlySpan<char> key, [MaybeNullWhen(false)] out KVValue value)
    {
        Split(key, out var parent, out var field);
        if (this.parents.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(parent, out var fields) && fields.TryGetValue(field, out value!))
        {
            return true;
        }

        value = null;
        return false;
    }

    public bool ContainsKey(string key) => this.TryGetValue(key, out _);

    public void Add(string key, KVValue value)
    {
        if (this.ContainsKey(key))
            throw new ArgumentException($"The path '{key}' already holds a value.", nameof(key));

        this.Set(key, value);
    }

    public bool Remove(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Split(key, out var parent, out var field);
        var lookup = this.parents.GetAlternateLookup<ReadOnlySpan<char>>();
        if (!lookup.TryGetValue(parent, out var fields) || !fields.TryGetValue(field, out _))
        {
            return false;
        }

        if (fields.Count == 1)
        {
            lookup.Remove(parent);
        }
        else
        {
            if (fields.IsShared)
            {
                lookup[parent] = fields = fields.Copy();
            }

            fields.Remove(field);
        }

        this.Count--;
        return true;
    }

    public void Clear()
    {
        this.parents.Clear();
        this.Count = 0;
    }

    /// <summary>The stored paths at or beneath a path; every path for an empty one.</summary>
    public IEnumerable<string> KeysUnder(string path)
    {
        if (path.Length > 0 && this.ContainsKey(path))
        {
            yield return path;
        }

        foreach (var (parent, fields) in this.parents)
        {
            if (!KVPath.IsSameOrDescendant(parent, path))
            {
                continue;
            }

            foreach (var (field, _) in fields.Enumerate())
            {
                yield return KVPath.Combine(parent, field);
            }
        }
    }

    /// <summary>Whether anything is stored at or beneath a path.</summary>
    public bool ContainsUnder(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (string.IsNullOrWhiteSpace(path))
        {
            return this.Count > 0;
        }

        if (this.ContainsKey(path) || this.parents.ContainsKey(path))
        {
            return true;
        }

        foreach (var parent in this.parents.Keys)
        {
            if (KVPath.IsSameOrDescendant(parent, path))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Removes everything at and beneath a path, except <paramref name="keepKey"/>.</summary>
    public void RemoveUnder(string path, string? keepKey = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        KVValue? kept = null;
        if (keepKey is not null)
        {
            this.TryGetValue(keepKey, out kept);
        }

        if (path.Length > 0)
        {
            this.Remove(path);
        }

        // A dictionary allows removing the current entry while it is enumerated.
        foreach (var (parent, fields) in this.parents)
        {
            if (KVPath.IsSameOrDescendant(parent, path))
            {
                this.Count -= fields.Count;
                this.parents.Remove(parent);
            }
        }

        if (kept is not null)
        {
            this.Set(keepKey!, kept);
        }
    }

    public IEnumerator<KeyValuePair<string, KVValue>> GetEnumerator()
    {
        foreach (var (parent, fields) in this.parents)
        {
            foreach (var (field, value) in fields.Enumerate())
            {
                yield return new KeyValuePair<string, KVValue>(KVPath.Combine(parent, field), value);
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

    void ICollection<KeyValuePair<string, KVValue>>.Add(KeyValuePair<string, KVValue> item) => this.Add(item.Key, item.Value);

    bool ICollection<KeyValuePair<string, KVValue>>.Contains(KeyValuePair<string, KVValue> item) =>
        this.TryGetValue(item.Key, out var value) && EqualityComparer<KVValue>.Default.Equals(value, item.Value);

    bool ICollection<KeyValuePair<string, KVValue>>.Remove(KeyValuePair<string, KVValue> item) =>
        ((ICollection<KeyValuePair<string, KVValue>>)this).Contains(item) && this.Remove(item.Key);

    void ICollection<KeyValuePair<string, KVValue>>.CopyTo(KeyValuePair<string, KVValue>[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        foreach (var entry in this)
        {
            array[arrayIndex++] = entry;
        }
    }

    internal void Set(ReadOnlySpan<char> key, KVValue value)
    {
        if (key.StartsWith('/'))
            throw new ArgumentException($"The path '{key}' must not start with '/'.", nameof(key));

        Split(key, out var parent, out var field);
        var lookup = this.parents.GetAlternateLookup<ReadOnlySpan<char>>();
        if (!lookup.TryGetValue(parent, out var fields))
        {
            lookup[parent] = fields = new KVFieldMap();
        }
        else if (fields.IsShared)
        {
            lookup[parent] = fields = fields.Copy();
        }

        if (fields.Set(field, value))
        {
            this.Count++;
        }
    }

    // Looks up a field by its two parts: the parent path (empty for a root field) and the name under it.
    internal bool TryGetValue(string parent, ReadOnlySpan<char> field, [MaybeNullWhen(false)] out KVValue value)
    {
        if (this.parents.TryGetValue(parent, out var fields) && fields.TryGetValue(field, out value!))
        {
            return true;
        }

        value = null;
        return false;
    }

    // Writes the flat object, putting each path together in one buffer instead of a string per entry.
    internal void WriteTo(Utf8JsonWriter writer, JsonConverter<KVValue> values, JsonSerializerOptions options)
    {
        var path = new char[256];
        writer.WriteStartObject();
        foreach (var (parent, fields) in this.parents)
        {
            if (parent.Length + 1 > path.Length)
            {
                path = new char[(parent.Length + 1) * 2];
            }

            parent.CopyTo(path);
            var start = parent.Length;
            if (start > 0)
            {
                path[start++] = '/';
            }

            foreach (var entry in fields.Small)
            {
                WriteEntry(ref path, start, entry.Name, entry.Value);
            }

            if (fields.Large is { } large)
            {
                foreach (var (name, value) in large)
                {
                    WriteEntry(ref path, start, name, value);
                }
            }
        }

        writer.WriteEndObject();

        void WriteEntry(ref char[] buffer, int start, string name, KVValue value)
        {
            if (start + name.Length > buffer.Length)
            {
                Array.Resize(ref buffer, (start + name.Length) * 2);
            }

            name.CopyTo(buffer.AsSpan(start));
            writer.WritePropertyName(buffer.AsSpan(0, start + name.Length));
            values.Write(writer, value, options);
        }
    }

    // "Items/i1/Name" is the field "Name" of the parent "Items/i1"; a root field has the empty parent.
    // A leading slash stays in the field, so "/Name" is not mistaken for "Name".
    private static void Split(ReadOnlySpan<char> path, out ReadOnlySpan<char> parent, out ReadOnlySpan<char> field)
    {
        var slash = path.LastIndexOf('/');
        parent = slash <= 0 ? default : path[..slash];
        field = slash == 0 ? path : path[(slash + 1)..];
    }
}
