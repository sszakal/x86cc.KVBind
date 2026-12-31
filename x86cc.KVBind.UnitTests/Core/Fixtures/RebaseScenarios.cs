using System.Collections;
using AwesomeAssertions;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// Rebases a draft with a choice for every entry and checks the result value by value: under an entry the chosen side
// as a whole, elsewhere the draft's edits over upstream's data. Plain comparisons, because the exhaustive test does
// this hundreds of thousands of times.
internal static class RebaseScenarios
{
    public static Dictionary<string, KVValue> RebaseAndCheckEveryDecision(
        KVOverlay draft, KVSnapshot committed, KVSnapshot target, IReadOnlyList<KVCommit> commits, Random random, int seed)
    {
        var edited = Describe(draft.Changes);
        var error = Rebase(draft, DraftScenarios.View(committed), target, DraftScenarios.View(target), commits, (entry, _) => Choose(entry, random), out var result);
        error.Should().BeNull("seed {0}\ndraft: {1}\nupstream: {2}", seed, edited, string.Join("\n  then ", commits.Select(commit => Describe(commit.Changes))));
        return result;
    }

    /// <summary>Null when the rebase gave exactly what was chosen, else what is wrong.</summary>
    public static string? Rebase(
        KVOverlay draft,
        Dictionary<string, KVValue> before,
        KVSnapshot target,
        Dictionary<string, KVValue> theirs,
        IReadOnlyList<KVCommit> commits,
        Func<KVConflict, int, KVConflictResolution> choose,
        out Dictionary<string, KVValue> result)
    {
        var mine = DraftScenarios.View(draft);
        draft.BeginRebase(target, commits);
        var open = draft.Conflicts.Where(entry => !entry.IsFixed).ToList();
        for (var i = 0; i < open.Count; i++) draft.ResolveConflict(open[i].Path, choose(open[i], i));

        var entries = draft.Conflicts.Where(entry => entry.Kind != KVConflictKind.Order).ToList();
        var story = $"[{string.Join(" | ", draft.Conflicts.Select(entry => $"{entry.Kind} {entry.Path} {entry.Resolution}"))}]";
        result = mine;
        if (draft.HasUnresolvedConflicts) return $"the rebase cannot be finished {story}";
        if (entries.Exists(entry => entries.Exists(other => other != entry && Under(entry.Path, other.Path)))) return $"entries overlap {story}";
        if (draft.IsRebasing) draft.FinishRebase();

        result = DraftScenarios.View(draft);
        foreach (var path in mine.Keys.Concat(theirs.Keys).Concat(before.Keys).Concat(result.Keys))
        {
            if (path.EndsWith("$items", StringComparison.Ordinal)) continue;

            var entry = entries.Find(entry => Under(path, entry.Path));
            var actual = result.GetValueOrDefault(path);
            var expected = Expected(entry, mine.GetValueOrDefault(path), theirs.GetValueOrDefault(path), before.GetValueOrDefault(path));
            var isRight = entry?.Resolution == KVConflictResolution.Both
                ? Elements(actual).SequenceEqual(Merged(Elements(before.GetValueOrDefault(path)), Elements(mine.GetValueOrDefault(path)), Elements(theirs.GetValueOrDefault(path))))
                : Equals(actual, expected);
            if (!isRight) return $"{path} is {Describe(actual)}, not {Describe(expected)} {story}";
        }

        return FindBrokenList(result) is { } list ? $"{list} {story}" : null;
    }

    // A collection that does not list exactly the items it holds data for.
    public static string? FindBrokenList(Dictionary<string, KVValue> view)
    {
        var held = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var path in view.Keys.Where(path => path.EndsWith("$items", StringComparison.Ordinal))) held[path[..^"$items".Length]] = [];

        foreach (var path in view.Keys)
        {
            foreach (var (collection, ids) in held)
            {
                if (path.StartsWith(collection, StringComparison.Ordinal) && path.Length != collection.Length + "$items".Length) ids.Add(path[collection.Length..].Split('/')[0]);
            }
        }

        foreach (var (collection, ids) in held)
        {
            var listed = (string[])view[collection + "$items"].Value!;
            if (listed.Length != ids.Count || !ids.SetEquals(listed)) return $"{collection} lists [{string.Join(' ', listed)}] but holds [{string.Join(' ', ids)}]";
        }

        return null;
    }

    public static string Describe(KVDictionary changes) =>
        string.Join(", ", changes.OrderBy(change => change.Key, StringComparer.Ordinal).Select(change => $"{change.Key}={Describe(change.Value)}"));

    private static string Describe(KVValue? value)
    {
        if (value is null) return "nothing";
        if (value == KVValue.Tombstone) return "X";
        if (value == KVValue.Replaced) return "R";
        return value.Value is IEnumerable list and not string ? $"[{string.Join(' ', list.Cast<object>())}]" : $"{value.Value}";
    }

    private static KVValue? Expected(KVConflict? entry, KVValue? mine, KVValue? theirs, KVValue? before) => entry switch
    {
        null => Equals(mine, before) ? theirs : mine,
        { Resolution: KVConflictResolution.Theirs } => theirs,
        { IsIncoming: true } => before,
        _ => mine,
    };

    private static KVConflictResolution Choose(KVConflict entry, Random random) => random.Next(entry.Kind == KVConflictKind.ElementMerge ? 3 : 2) switch
    {
        0 => KVConflictResolution.Ours,
        1 => KVConflictResolution.Theirs,
        _ => KVConflictResolution.Both,
    };

    // Upstream's list without what the draft removed, followed by what the draft added.
    private static List<object> Merged(List<object> before, List<object> mine, List<object> theirs)
    {
        var merged = theirs.Where(element => mine.Contains(element) || !before.Contains(element)).ToList();
        merged.AddRange(mine.Where(element => !before.Contains(element) && !merged.Contains(element)));
        return merged;
    }

    private static List<object> Elements(KVValue? value) => value?.Value is IEnumerable elements ? [.. elements.Cast<object>()] : [];

    private static bool Under(string path, string ancestor) =>
        path.StartsWith(ancestor, StringComparison.Ordinal) && (path.Length == ancestor.Length || path[ancestor.Length] == '/');
}
