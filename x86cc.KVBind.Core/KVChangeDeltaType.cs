namespace x86cc.KVBind.Core;

public enum KVChangeDeltaType
{
    Added,
    Updated,
    Removed,

    /// <summary>The items of the collection at the path are in another order. Only in <see cref="KVRootNode.GetAllChanges"/>;
    /// a patch reports the item it moved as <see cref="Updated"/>.</summary>
    Reordered
}