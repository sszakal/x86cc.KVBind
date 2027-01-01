using System;
using System.Collections.Generic;
using System.Linq;

namespace x86cc.KVBind.Core.Model;

// Folds a sequence of commits into one change-set over the snapshot the first of them was made on.
internal static class KVCommitFold
{
    public static KVOverlay Fold(KVSnapshot baseSnapshot, IEnumerable<KVCommit> commits)
    {
        ArgumentNullException.ThrowIfNull(baseSnapshot);
        ArgumentNullException.ThrowIfNull(commits);

        // Replayed through an overlay, so that the last write wins and a deletion takes what is beneath it along.
        var overlay = KVOverlay.Create(baseSnapshot, "upstream");
        foreach (var (path, value) in commits.SelectMany(commit => commit.Changes))
        {
            if (value == KVValue.Tombstone)
            {
                overlay.Remove(path);
                continue;
            }

            ReviveDeletedAncestor(overlay, path);
            if (value == KVValue.Replaced) overlay.ResetSubtree(path);
            else overlay.Set(path, value);
        }

        DropWhatTheBaseHas(overlay);
        return overlay;
    }

    // An item one commit deleted and a later one added again under the same id: the deletion would go on hiding the
    // new item, so it becomes the replacement of what the base held there.
    private static void ReviveDeletedAncestor(KVOverlay overlay, string path)
    {
        if (!overlay.IsRemoved(path)) return;
        foreach (var ancestor in KVPath.Ancestors(path)) overlay.ReviveRemovedPath(ancestor);
    }

    // Entries that do not differ from the base: values it has too, and deletions of what it does not have.
    private static void DropWhatTheBaseHas(KVOverlay overlay)
    {
        // A replaced object that writes every path the base had there hides nothing.
        foreach (var path in overlay.Changes.Where(change => change.Value == KVValue.Replaced).Select(change => change.Key).ToList())
        {
            if (overlay.Snapshot.Data.KeysUnder(path).All(overlay.Changes.ContainsKey)) overlay.Changes.Remove(path);
        }

        foreach (var key in overlay.Changes.Keys.ToList())
        {
            var value = overlay.Changes[key];
            if (value == KVValue.Replaced || overlay.IsInReplaced(key)) continue; // states the whole object

            if (value == KVValue.Tombstone)
            {
                if (!overlay.Snapshot.ContainsPathOrDescendant(key))
                    overlay.Changes.Remove(key);
            }
            else
            {
                overlay.Snapshot.TryGet(key, out var baseValue);
                if (KVMerge.ValueEquals(value, baseValue))
                    overlay.Changes.Remove(key);
            }
        }
    }
}
