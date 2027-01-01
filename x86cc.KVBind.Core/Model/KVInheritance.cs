using System;
using System.Collections.Generic;
using System.Linq;

namespace x86cc.KVBind.Core.Model;

// What a child aggregate has from its parent: the root members the definition declares inherited, with everything in
// them, are read from the parent's snapshot and cannot be written. Given when the child is bound, never stored.
internal sealed class KVInheritance(KVSnapshot source, IReadOnlyList<string> prefixes)
{
    // An array, as this is asked on every read of a child.
    private readonly string[] prefixes = prefixes.ToArray();

    public KVSnapshot Source { get; } = source;

    public IEnumerable<KeyValuePair<string, KVValue>> Values => this.Source.Data.Where(entry => this.Covers(entry.Key));

    public bool Covers(ReadOnlySpan<char> path)
    {
        foreach (var prefix in this.prefixes)
        {
            if (KVPath.IsSameOrDescendant(path, prefix)) return true;
        }

        return false;
    }
}
