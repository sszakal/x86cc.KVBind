using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

public abstract class KVCollectionItemNode : KVNode
{
    internal override string? ResetKeepKey => KVTypeToken.PathFor(this.Model.DataPath);

    // Item ID is the last path segment of the model's DataPath — no need to store it separately.
    public string? ItemId()
    {
        this.EnsureNotDetached();
        var path = this.Model?.DataPath;
        return string.IsNullOrWhiteSpace(path) ? null : KVPath.LastSegment(path);
    }

    public string? ItemType()
    {
        this.EnsureNotDetached();
        return KVTypeToken.Read(this.Model);
    }
}
