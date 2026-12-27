using System.Text.Json;
using AwesomeAssertions;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// What the scenario tests compare: the data a user sees, as paths and values.
internal static class DraftScenarios
{
    public static Dictionary<string, KVValue> View(KVSnapshot snapshot) => View(KVOverlay.Create(snapshot, "reader"));

    public static Dictionary<string, KVValue> View(KVOverlay overlay)
    {
        var view = new Dictionary<string, KVValue>(StringComparer.Ordinal);
        foreach (var path in overlay.Snapshot.Data.Keys.Union(overlay.Changes.Keys, StringComparer.Ordinal))
        {
            if (overlay.TryGet(path, out var value)) view[path] = value!;
        }

        return view;
    }

    public static void ShouldShow(Dictionary<string, KVValue> actual, Dictionary<string, KVValue> expected, string because)
    {
        var missing = expected.Keys.Except(actual.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var extra = actual.Keys.Except(expected.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var different = expected.Where(pair => actual.TryGetValue(pair.Key, out var value) && !pair.Value.Equals(value)).Select(pair => pair.Key).ToList();
        (missing.Count + extra.Count + different.Count).Should().Be(
            0, "{0}; missing: {1}; extra: {2}; different: {3}", because, string.Join(", ", missing), string.Join(", ", extra), string.Join(", ", different));
    }

    // Every collection lists exactly the items it holds data for.
    public static void ShouldListWhatItHolds(Dictionary<string, KVValue> view, string because)
    {
        foreach (var (path, value) in view.Where(pair => pair.Key.EndsWith("$items", StringComparison.Ordinal)))
        {
            var collection = path[..^"$items".Length];
            var held = view.Keys
                .Where(key => key.StartsWith(collection, StringComparison.Ordinal) && key != path)
                .Select(key => key[collection.Length..].Split('/')[0])
                .Distinct(StringComparer.Ordinal);
            ((string[])value.Value!).Should().OnlyHaveUniqueItems().And.BeEquivalentTo(held, "{0} lists what it holds: {1}", path, because);
        }
    }

    public static T Stored<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    // A draft as a store returns it: every part written and read back, a rebase in progress included.
    public static KVOverlay Reload(KVOverlay draft)
    {
        var loaded = KVOverlay.Create(Stored(draft.Snapshot), draft.User);
        loaded.Changes = Stored(draft.Changes);
        if (draft.IsRebasing) loaded.RestoreRebaseState(Stored(draft.RebaseTarget!), Stored(draft.Conflicts));
        return loaded;
    }
}
