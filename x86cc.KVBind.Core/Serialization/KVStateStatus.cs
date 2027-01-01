namespace x86cc.KVBind.Core.Serialization;

/// <summary>Whether a state read from JSON can be used, and if not, what it waits for.</summary>
public enum KVStateStatus
{
    /// <summary>Bound to its data: it can be read, edited and saved.</summary>
    Bound,

    /// <summary>Nothing it waited for is missing any more: call <c>state.Bind()</c>.</summary>
    ReadyToBind,

    /// <summary>A draft that was stored without the snapshot it is based on: attach it (<c>TryAttachBase</c>, <c>AttachBase</c>).</summary>
    NeedsBase,

    /// <summary>
    /// Migrations are pending: run them with <see cref="KVDocuments.MigrateAsync"/>, or move a draft onto the migrated
    /// aggregate with <see cref="KVDocuments.MigrateDraftsAsync"/>.
    /// </summary>
    NeedsMigration,

    /// <summary>
    /// It had a migration this version of the application does not have: a newer version stored it, or the migration was
    /// removed or renamed. This version can neither use nor save it; the rest of the document can be read.
    /// </summary>
    FromNewerVersion,

    /// <summary>It inherits from a parent: bind it with the parent (<c>state.Bind(parent)</c>).</summary>
    NeedsParent,

    /// <summary>A draft whose rebase is in progress: finish the rebase on its overlay, then bind it.</summary>
    Rebasing,

    /// <summary>It holds no data: it was neither created with <c>KVRootNode.CreateNew</c> nor read from JSON.</summary>
    Empty,
}
