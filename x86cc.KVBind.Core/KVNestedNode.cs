using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

public abstract class KVNestedNode : KVNode
{
    internal override string? ResetKeepKey => KVTypeToken.PathFor(this.Model.DataPath);

    public string? ItemType()
    {
        this.EnsureNotDetached();
        return KVTypeToken.Read(this.Model);
    }
}
