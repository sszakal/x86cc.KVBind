using Meziantou.Framework.InlineSnapshotTesting.Serialization;

namespace x86cc.KVBind.UnitTests;

// Text that is already formatted for an inline snapshot and goes into it as it is.
internal sealed record SnapshotText(string Text);

internal sealed class SnapshotTextSerializer(SnapshotSerializer others) : SnapshotSerializer
{
    public override string? Serialize(object? value) => value is SnapshotText text ? text.Text : others.Serialize(value);
}
