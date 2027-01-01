using System;
using System.Collections.Concurrent;

namespace x86cc.KVBind.Core.Model;

// The path segments that definitions declare (fields, groups, collections, nested nodes). Every aggregate of a
// model repeats them, so they share one string each. Only declared names are kept: the item ids between them are
// unique, and would fill a pool that took any name it saw.
internal static class KVFieldNames
{
    private static readonly ConcurrentDictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        [KVTypeToken.Key] = KVTypeToken.Key,
        [KVItemList.Key] = KVItemList.Key,
    };

    public static void Declare(string path)
    {
        foreach (var name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            Names.TryAdd(name, name);
        }
    }

    public static string Get(ReadOnlySpan<char> name) =>
        Names.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var declared) ? declared : name.ToString();
}
