using System.Text;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Migrations;

// Migrations as text for inline snapshots.
internal static class MigrationText
{
    // Every value a migration added (+), removed (-) or replaced (~). What is not listed did not change.
    public static SnapshotText Changes(KVSnapshot before, KVSnapshot after)
    {
        var text = new StringBuilder($"{before.LastMigration ?? "(none)"} → {after.LastMigration ?? "(none)"}");
        foreach (var path in before.Data.Keys.Union(after.Data.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var old = before.Data.GetValueOrDefault(path);
            var now = after.Data.GetValueOrDefault(path);
            if (old is null) text.Append($"\n+ {path}: {RebaseText.Value(now)}");
            else if (now is null) text.Append($"\n- {path}: {RebaseText.Value(old)}");
            else if (!KVMerge.ValueEquals(old, now)) text.Append($"\n~ {path}: {RebaseText.Value(old)} → {RebaseText.Value(now)}");
        }

        return new SnapshotText(text.ToString());
    }

    // What a draft migration reports, and the draft it leaves.
    public static SnapshotText Draft(KVDraftMigrationResult result, KVOverlay draft)
    {
        var text = new StringBuilder($"{result.Outcome}: {result.FromMigration ?? "(none)"} → {result.ToMigration ?? "(none)"}");
        if (result.AbandonedRebase) text.Append("\nAbandoned a rebase in progress");
        foreach (var conflict in result.ResolvedConflicts) RebaseText.AppendEntry(text, conflict);
        foreach (var removal in result.RemovedByMigration) text.Append($"\nRemoved by {removal.MigrationId}: {removal.Path}: {RebaseText.Value(removal.Value)}");
        return new SnapshotText(text.Append('\n').Append(RebaseText.Result(draft).Text).ToString());
    }
}
