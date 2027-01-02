using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// KVBind's own results as text for inline snapshots: complete, one line per entry, ordered by path.
internal static class KVText
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Stored values (a snapshot's data, a draft's or a commit's changes), with $type and $items.
    public static SnapshotText Of(KVDictionary data) =>
        Lines(data.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => $"{entry.Key}: {Value(entry.Value)}"));

    // Added (+), removed (-), updated (~) and reordered (↕) paths, with the values where the change carries them.
    public static SnapshotText Of(IEnumerable<KVChangeDelta> changes) =>
        Lines(changes.OrderBy(change => change.Path, StringComparer.Ordinal).Select(change => change.ChangeType switch
        {
            KVChangeDeltaType.Added => $"+ {change.Path}{Values(change)}",
            KVChangeDeltaType.Removed => $"- {change.Path}{Values(change)}",
            KVChangeDeltaType.Updated => $"~ {change.Path}{Values(change)}",
            KVChangeDeltaType.Reordered => $"↕ {change.Path}",
            _ => $"? {change.Path}{Values(change)}",
        }));

    // Errors, in the order they are reported.
    public static SnapshotText Of(IEnumerable<KVValidationError> errors) =>
        Lines(errors.Select(error => $"{error.Path}: {error.Code}: {error.Message}"));

    // A value as JSON. Its type is named unless the JSON shows it; null is a value that is absent.
    public static string Value(KVValue? value)
    {
        if (value is null) return "(none)";
        if (value == KVValue.Replaced) return "(replaced)";
        return value == KVValue.Tombstone ? "(deleted)" : Raw(value.Value);
    }

    private static string Values(KVChangeDelta change) => (change.OldValue, change.NewValue) switch
    {
        (null, null) => string.Empty,
        (null, var now) => $": {Raw(now)}",
        (var old, null) => $": {Raw(old)}",
        var (old, now) => $": {Raw(old)} → {Raw(now)}",
    };

    private static string Raw(object? value)
    {
        if (value is null) return "null";
        var json = JsonSerializer.Serialize(value, value.GetType(), Json);
        return value is string or bool or int or string[] ? json : $"{json} ({value.GetType().Name})";
    }

    private static SnapshotText Lines(IEnumerable<string> lines)
    {
        var text = new StringBuilder().AppendJoin('\n', lines);
        return new SnapshotText(text.Length == 0 ? "(nothing)" : text.ToString());
    }
}
