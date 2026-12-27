using System.Text;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// A rebase as text for inline snapshots. The default serializer leaves out enum members whose value is 0
// (a Value conflict, Unresolved) and shows a deletion as "{}"; here every entry states all of it.
internal static class RebaseText
{
    // The review list, in its own order: each entry with its kind, whether it can be chosen, and the choice.
    public static SnapshotText Review(KVRebaseOutcome outcome, KVOverlay overlay)
    {
        var text = new StringBuilder().Append(outcome);
        foreach (var entry in overlay.Conflicts) AppendEntry(text, entry);
        return new SnapshotText(text.ToString());
    }

    // What the user sees after the rebase, and what the draft still holds against its new base.
    public static SnapshotText Result(KVOverlay overlay)
    {
        var text = new StringBuilder("Data:");
        foreach (var path in overlay.Snapshot.Data.Keys.Union(overlay.Changes.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (overlay.TryGet(path, out var value)) text.Append($"\n  {path}: {KVText.Value(value)}");
        }

        text.Append("\nDraft:");
        foreach (var path in overlay.Changes.Keys.Order(StringComparer.Ordinal))
        {
            text.Append($"\n  {path}: {KVText.Value(overlay.Changes[path])}");
        }

        if (overlay.IsRebasing) text.Append("\nStill rebasing");
        return new SnapshotText(text.ToString());
    }

    public static void AppendEntry(StringBuilder text, KVConflict entry)
    {
        text.Append($"\n{entry.Path}: {entry.Kind} ({Role(entry)}, {entry.Resolution})");
        text.Append($"\n  base:   {KVText.Value(entry.BaseValue)}");
        text.Append($"\n  theirs: {KVText.Value(entry.MainValue)}");
        text.Append($"\n  mine:   {KVText.Value(entry.OursValue)}");
        if (entry.MergedValue is not null) text.Append($"\n  both:   {KVText.Value(entry.MergedValue)}");
    }

    private static string Role(KVConflict entry) => entry switch
    {
        { RequiresResolution: true } => "conflict",
        { IsIncoming: true } => "incoming",
        { IsFixed: true } => "fixed",
        _ => "unknown",
    };
}
