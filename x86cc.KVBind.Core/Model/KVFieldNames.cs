using System;
using System.Collections.Concurrent;
using System.Threading;

namespace x86cc.KVBind.Core.Model;

// Field names come from the models, so there are few and every aggregate repeats them: they share one string per
// name. The pool is bounded because names arrive in documents.
internal static class KVFieldNames
{
    private const int MaxNames = 8192;
    private const int MaxLength = 64;

    private static readonly ConcurrentDictionary<string, string> Names = new(StringComparer.Ordinal);
    private static int count;

    public static string Get(ReadOnlySpan<char> name, KVValue value)
    {
        // The name of a deleted entry is often an item id; ids are unique and would fill the pool.
        if (name.Length > MaxLength || value == KVValue.Tombstone)
        {
            return name.ToString();
        }

        if (Names.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var pooled))
        {
            return pooled;
        }

        var created = name.ToString();
        if (Volatile.Read(ref count) >= MaxNames)
        {
            return created;
        }

        if (Names.TryAdd(created, created))
        {
            Interlocked.Increment(ref count);
            return created;
        }

        return Names[created];
    }
}
