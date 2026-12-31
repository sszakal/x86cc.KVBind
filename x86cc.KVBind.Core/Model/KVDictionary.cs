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
/// always ordinal. In memory it is a tree with one node per object on those paths (<c>Items</c>, then <c>i1</c>),
/// so an item's id is held once instead of being repeated in every path beneath it, and declared names are
/// shared by all aggregates. Copies share the tree; a copy that writes first copies the nodes on the way.
/// </summary>
/// <remarks>
/// Enumerating it creates the path strings; to work on a subtree use <see cref="KeysUnder"/>,
/// <see cref="ContainsUnder"/> or <see cref="RemoveUnder"/>, which go straight to it.
/// </remarks>
[JsonConverter(typeof(KVDictionaryJsonConverter))]
public sealed class KVDictionary : IDictionary<string, KVValue>, IReadOnlyDictionary<string, KVValue>
{
    private Node root;

    // Marks the nodes only this dictionary uses, which it may change in place.
    private object owner = new();

    // How many entries are tombstones or replaced objects: with none, nothing can be hidden by an ancestor.
    private int markers;

    // Changes whenever a path may lead to another node, so that a remembered node (Place) is looked up again.
    private int version;

    // Counts added and removed entries, so that enumerating a dictionary that is changed meanwhile fails instead
    // of silently missing entries. Replacing a value is allowed, as in any dictionary.
    private int modifications;

    public KVDictionary() => this.root = new Node(this.owner);

    public KVDictionary(IEnumerable<KeyValuePair<string, KVValue>> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source is KVDictionary other)
        {
            other.owner = new object(); // from now on neither side owns the shared nodes
            this.root = other.root;
            this.markers = other.markers;
            this.Count = other.Count;
            return;
        }

        this.root = new Node(this.owner);
        foreach (var (path, value) in source)
        {
            this.Add(path, value);
        }
    }

    /// <summary>What a path's ancestors in a change-set say about the base's value there (see <see cref="CoverOf"/>).</summary>
    internal enum Cover
    {
        None, // it shows through
        Replaced, // it is gone, but the changes may hold a new value there
        Deleted, // nothing is there
    }

    public int Count { get; private set; }

    public IEnumerable<string> Keys => this.Select(entry => entry.Key);

    public IEnumerable<KVValue> Values => this.Select(entry => entry.Value);

    [SuppressMessage("Major Code Smell", "S2365:Properties should not make collection or array copies", Justification = "Required by IDictionary; Keys and Values do not copy.")]
    ICollection<string> IDictionary<string, KVValue>.Keys => [.. this.Keys];

    [SuppressMessage("Major Code Smell", "S2365:Properties should not make collection or array copies", Justification = "Required by IDictionary; Keys and Values do not copy.")]
    ICollection<KVValue> IDictionary<string, KVValue>.Values => [.. this.Values];

    bool ICollection<KeyValuePair<string, KVValue>>.IsReadOnly => false;

    public KVValue this[string key]
    {
        get
        {
            return this.TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"The path '{key}' holds no value.");
        }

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
        var slash = key.LastIndexOf('/');
        var node = slash switch
        {
            < 0 => this.root,
            0 => null, // "/Name" is not "Name"
            _ => this.FindNode(key[..slash]),
        };
        value = node?.Values.Find(key[(slash + 1)..]);
        return value is not null;
    }

    public bool ContainsKey(string key) => this.TryGetValue(key, out _);

    public void Add(string key, KVValue value)
    {
        if (this.ContainsKey(key))
            throw new ArgumentException($"The path '{key}' already holds a value.", nameof(key));

        this.Set(key.AsSpan(), value);
    }

    public bool Remove(string key)
    {
        if (!this.TryGetValue(key, out var value))
        {
            return false;
        }

        this.Forget(1, IsMarker(value) ? 1 : 0);
        this.RemoveFrom(this.WritableRoot(), key, subtree: false);
        return true;
    }

    public void Clear()
    {
        this.root = new Node(this.owner);
        this.Count = 0;
        this.markers = 0;
        this.version++;
        this.modifications++;
    }

    /// <summary>The stored paths at or beneath a path; every path for an empty one.</summary>
    public IEnumerable<string> KeysUnder(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (string.IsNullOrWhiteSpace(path))
        {
            return this.Keys;
        }

        var beneath = this.FindNode(path) is { } node ? this.Enumerate(node, path).Select(entry => entry.Key) : [];
        return this.ContainsKey(path) ? beneath.Prepend(path) : beneath;
    }

    /// <summary>Whether anything is stored at or beneath a path.</summary>
    public bool ContainsUnder(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return string.IsNullOrWhiteSpace(path)
            ? this.Count > 0
            : this.ContainsKey(path) || this.FindNode(path) is not null; // no node is ever left empty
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

        if (string.IsNullOrWhiteSpace(path))
        {
            this.Clear();
        }
        else
        {
            this.Remove(path);
            if (this.FindNode(path) is { } node)
            {
                var (entries, deleted) = Tally(node);
                this.Forget(entries, deleted);
                this.RemoveFrom(this.WritableRoot(), path, subtree: true);
            }
        }

        if (kept is not null)
        {
            this.Set(keepKey, kept);
        }
    }

    public IEnumerator<KeyValuePair<string, KVValue>> GetEnumerator() => this.Enumerate(this.root, prefix: null).GetEnumerator();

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
        ArgumentNullException.ThrowIfNull(value);
        if (key.StartsWith('/'))
            throw new ArgumentException($"The path '{key}' must not start with '/'.", nameof(key));

        var node = this.WritableRoot();
        for (var slash = key.IndexOf('/'); slash >= 0; slash = key.IndexOf('/'))
        {
            node = this.WritableChild(node, key[..slash]);
            key = key[(slash + 1)..];
        }

        var replaced = node.Values.Set(key, value);
        if (replaced is null)
        {
            this.Count++;
            this.modifications++;
        }

        if (IsMarker(replaced)) this.markers--;
        if (IsMarker(value)) this.markers++;
    }

    // A field by its parent path (empty for a root field) and name. The place of the parent is remembered in
    // place, so that reading another field of the same object goes straight to it.
    internal bool TryGetValue(string parent, ReadOnlySpan<char> field, ref Place? place, [MaybeNullWhen(false)] out KVValue value)
    {
        var known = place;
        if (known is null || known.Dictionary != this || known.Version != this.version)
        {
            place = known = new Place(this, this.version, this.FindNode(parent));
        }

        value = known.Node?.Values.Find(field);
        return value is not null;
    }

    // The names stored directly under a path (empty for the root): of values, and of the objects that hold more.
    internal (List<string> Values, List<string> Objects) NamesIn(string path)
    {
        var values = new List<string>();
        var objects = new List<string>();
        if (this.FindNode(path) is { } node)
        {
            foreach (var entry in node.Values) values.Add(entry.Name);
            foreach (var child in node.Children) objects.Add(child.Name);
        }

        return (values, objects);
    }

    internal bool HasTombstone(string path) => this.markers > 0 && this.TryGetValue(path, out var value) && value == KVValue.Tombstone;

    // What the markers on the way to a path say about the base beneath them: Deleted when the path or an ancestor holds a
    // tombstone, Replaced when an ancestor (with orSelf also the path itself) is a replaced object.
    internal Cover CoverOf(ReadOnlySpan<char> path, bool orSelf = false)
    {
        var cover = Cover.None;
        if (this.markers == 0)
        {
            return cover;
        }

        var node = this.root;
        while (true)
        {
            var slash = path.IndexOf('/');
            var segment = slash < 0 ? path : path[..slash];
            var value = node.Values.Find(segment);
            if (value == KVValue.Tombstone) return Cover.Deleted;
            if (value == KVValue.Replaced && (slash >= 0 || orSelf)) cover = Cover.Replaced;
            if (slash < 0 || node.Children.Find(segment) is not { } child) return cover;

            node = child;
            path = path[(slash + 1)..];
        }
    }

    // Writes the flat object, putting each path together in one buffer instead of a string per entry.
    internal void WriteTo(Utf8JsonWriter writer, JsonConverter<KVValue> values, JsonSerializerOptions options)
    {
        var path = new char[256];
        writer.WriteStartObject();
        WriteNode(this.root, 0);
        writer.WriteEndObject();

        void WriteNode(Node node, int start)
        {
            foreach (var entry in node.Values)
            {
                var end = Append(entry.Name, start); // may replace the buffer, so before using it
                writer.WritePropertyName(path.AsSpan(0, end));
                values.Write(writer, entry.Item, options);
            }

            foreach (var child in node.Children)
            {
                var end = Append(child.Name, start);
                path[end] = '/';
                WriteNode(child.Item, end + 1);
            }
        }

        int Append(string name, int start)
        {
            var end = start + name.Length;
            if (end + 1 > path.Length)
            {
                Array.Resize(ref path, (end + 1) * 2);
            }

            name.CopyTo(path.AsSpan(start));
            return end;
        }
    }

    private static bool IsMarker(KVValue? value) => value == KVValue.Tombstone || value == KVValue.Replaced;

    private static (int Entries, int Markers) Tally(Node node)
    {
        var entries = node.Values.Count;
        var deleted = 0;
        foreach (var entry in node.Values)
        {
            if (IsMarker(entry.Item)) deleted++;
        }

        foreach (var child in node.Children)
        {
            var (childEntries, childDeleted) = Tally(child.Item);
            entries += childEntries;
            deleted += childDeleted;
        }

        return (entries, deleted);
    }

    // Level by level, so that an object's own values come before what it contains. Applying a commit relies on
    // it: the deletion of an item must come before what was written into it again.
    private IEnumerable<KeyValuePair<string, KVValue>> Enumerate(Node start, string? prefix)
    {
        var expected = this.modifications;
        var pending = new Queue<(Node Node, string? Prefix)>();
        pending.Enqueue((start, prefix is null ? null : prefix + "/"));
        while (pending.TryDequeue(out var next))
        {
            foreach (var entry in next.Node.Values)
            {
                yield return new KeyValuePair<string, KVValue>(next.Prefix + entry.Name, entry.Item);
                if (this.modifications != expected)
                    throw new InvalidOperationException("The dictionary was modified while it was enumerated.");
            }

            foreach (var child in next.Node.Children)
            {
                pending.Enqueue((child.Item, next.Prefix + child.Name + "/"));
            }
        }
    }

    private Node? FindNode(ReadOnlySpan<char> path)
    {
        var node = this.root;
        while (path.Length > 0)
        {
            var slash = path.IndexOf('/');
            if (node.Children.Find(slash < 0 ? path : path[..slash]) is not { } child)
            {
                return null;
            }

            node = child;
            path = slash < 0 ? default : path[(slash + 1)..];
        }

        return node;
    }

    private Node WritableRoot()
    {
        if (this.root.Owner != this.owner)
        {
            this.root = this.root.CopyFor(this.owner);
            this.version++;
        }

        return this.root;
    }

    private Node WritableChild(Node parent, ReadOnlySpan<char> name)
    {
        var child = parent.Children.Find(name);
        if (child is null || child.Owner != this.owner)
        {
            child = child?.CopyFor(this.owner) ?? new Node(this.owner);
            parent.Children.Set(name, child);
            this.version++;
        }

        return child;
    }

    // Removes one existing entry, or the existing node, at a path beneath a writable node; nodes left empty go too.
    private void RemoveFrom(Node node, ReadOnlySpan<char> path, bool subtree)
    {
        var slash = path.IndexOf('/');
        if (slash >= 0)
        {
            var name = path[..slash];
            var child = this.WritableChild(node, name);
            this.RemoveFrom(child, path[(slash + 1)..], subtree);
            if (child.Values.Count == 0 && child.Children.Count == 0)
            {
                node.Children.Remove(name);
                this.version++;
            }
        }
        else if (subtree)
        {
            node.Children.Remove(path);
            this.version++;
        }
        else
        {
            node.Values.Remove(path);
        }
    }

    private void Forget(int entries, int deleted)
    {
        this.modifications++;
        this.Count -= entries;
        this.markers -= deleted;
    }

    /// <summary>Where a parent path leads in one dictionary; immutable, so it can be replaced while it is read.</summary>
    internal sealed class Place
    {
        internal Place(KVDictionary dictionary, int version, Node? node)
        {
            this.Dictionary = dictionary;
            this.Version = version;
            this.Node = node;
        }

        internal KVDictionary Dictionary { get; }

        internal int Version { get; }

        internal Node? Node { get; }
    }

    /// <summary>One object on the stored paths: its own values and the objects beneath it, by segment.</summary>
    [SuppressMessage("StyleCop.CSharp.MaintainabilityRules", "SA1401:Fields should be private", Justification = "The maps are mutable structs: a property would hand out copies.")]
    internal sealed class Node(object owner)
    {
        public readonly object Owner = owner;
        public KVNameMap<KVValue> Values;
        public KVNameMap<Node> Children;

        public Node CopyFor(object newOwner) => new(newOwner) { Values = this.Values.Copy(), Children = this.Children.Copy() };
    }
}
