using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace x86cc.KVBind.Core.Model;

// The list of a collection's items, stored at "<collection>/$items".
internal static class KVItemList
{
    public const string Key = "$items";

    /// <summary>Where the list is stored that an item, by its path, would be in.</summary>
    public static string PathFor(string itemPath) => KVPath.Combine(KVPath.ParentPath(itemPath), Key);

    public static bool IsListPath(string path) => path.EndsWith("/" + Key, StringComparison.Ordinal);

    /// <summary>
    /// The ids in the order they are stored, the first occurrence of each. The order is part of the value: a merge
    /// builds lists from these, so a set here would make the order of a collection depend on hashing.
    /// </summary>
    public static List<string> Read(KVValue? value)
    {
        if (value is null || value == KVValue.Tombstone) return [];
        IEnumerable<string> ids = value.Value switch
        {
            string[] array => array,
            object[] array => array.OfType<string>(),
            JsonElement { ValueKind: JsonValueKind.Array } json => json.EnumerateArray().Select(element => element.GetString() ?? string.Empty).Where(id => id.Length > 0),
            _ => [],
        };
        return ids.Distinct(StringComparer.Ordinal).ToList();
    }

    public static KVValue ToValue(IEnumerable<string> ids) => KVValue.FromObject(ids.ToArray());

    public static bool AreSame(IEnumerable<string> ids, IEnumerable<string> others) => ids.SequenceEqual(others, StringComparer.Ordinal);

    /// <summary>
    /// Puts an id that <paramref name="committed"/> lists back into <paramref name="ids"/>: after the nearest one before
    /// it that is still there, else at the start.
    /// </summary>
    public static void Restore(List<string> ids, List<string> committed, string id)
    {
        var index = 0;
        for (var i = committed.IndexOf(id) - 1; i >= 0 && index == 0; i--)
            index = ids.IndexOf(committed[i]) + 1;

        ids.Insert(index, id);
    }
}
