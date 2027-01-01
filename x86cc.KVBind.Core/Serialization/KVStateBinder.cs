using System;
using System.Linq;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core.Serialization;

// Turns a state into what is stored and back.
internal static class KVStateBinder
{
    public static KVStoredState Store(KVRootNode root, bool draftsIncludeBase)
    {
        var overlay = OverlayOf(root);
        var status = StatusOf(root);
        if (!overlay.IsDraft && (overlay.HasChanges || overlay.IsRebasing))
        {
            throw new InvalidOperationException(
                $"'{root.GetType().Name}' has changes that are not committed. Commit them (Commit), or edit a draft (OpenDraft).");
        }

        if (status is not (KVStateStatus.Bound or KVStateStatus.Rebasing))
            throw new InvalidOperationException($"'{root.GetType().Name}' cannot be saved before it is bound ({status}).");

        var includesSnapshot = !overlay.IsDraft || draftsIncludeBase;
        return new KVStoredState
        {
            Snapshot = includesSnapshot ? overlay.Snapshot : null,
            BaseCommitId = includesSnapshot ? null : overlay.BaseCommitId,
            Changes = overlay.IsDraft ? overlay.Changes : null,
            User = overlay.IsDraft ? overlay.User : null,
            RebaseTarget = overlay.RebaseTarget,
            Conflicts = overlay.IsRebasing ? overlay.Conflicts : null,
        };
    }

    public static void Load(KVRootNode root, KVStoredState stored, KVNodeDefinition definition)
    {
        if (stored.Changes is not null)
        {
            root.LoadedDraft = (stored, definition);
            if (stored.Snapshot is not null) AttachBase(root, stored.Snapshot);
            return;
        }

        if (stored.Snapshot is null) return;
        root.Loaded = (KVOverlay.Create(stored.Snapshot, "system"), definition);
        if (StatusOf(root) == KVStateStatus.ReadyToBind) BindNow(root);
    }

    // The draft as it was before it was stored, over its own copy of the snapshot it is based on.
    public static void AttachBase(KVRootNode draft, KVSnapshot snapshot)
    {
        var (stored, definition) = draft.LoadedDraft!.Value;
        var overlay = KVOverlay.Create(snapshot.Clone(), stored.User!);
        overlay.IsDraft = true;
        overlay.Changes = stored.Changes!;
        if (stored.RebaseTarget is not null) overlay.RestoreRebaseState(stored.RebaseTarget, stored.Conflicts ?? []);

        draft.LoadedDraft = null;
        draft.Loaded = (overlay, definition);
        if (StatusOf(draft) == KVStateStatus.ReadyToBind) BindNow(draft);
    }

    // What the state waits for.
    public static KVStateStatus StatusOf(KVRootNode root)
    {
        if (root.IsBound) return KVStateStatus.Bound;
        if (root.LoadedDraft is not null) return KVStateStatus.NeedsBase;
        if (root.Loaded is not var (overlay, definition)) return KVStateStatus.Empty;
        if (overlay.Snapshot.IsFromNewerVersion(definition)) return KVStateStatus.FromNewerVersion;
        if (overlay.Snapshot.HasPendingMigrations(definition)) return KVStateStatus.NeedsMigration;
        if (overlay.IsRebasing) return KVStateStatus.Rebasing;
        return overlay is { IsMarkedChild: true, HasInheritance: false } ? KVStateStatus.NeedsParent : KVStateStatus.ReadyToBind;
    }

    public static KVOverlay RequireCommitted(KVRootNode state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var status = state.GetStatus();
        if (status != KVStateStatus.Bound) throw NotUsable(state, status);

        var overlay = state.Model.Overlay;
        if (overlay.IsDraft) throw new InvalidOperationException($"This '{state.GetType().Name}' is a draft; the committed state is needed.");
        return overlay;
    }

    public static bool IsRebasing(KVRootNode root) => OverlayOf(root).IsRebasing;

    public static KVOverlay OverlayOf(KVRootNode root) =>
        root.Model?.Overlay ?? root.Loaded?.Overlay ?? throw NotUsable(root, StatusOf(root));

    public static KVNodeDefinition DefinitionOf(KVRootNode root) => root.Definition ?? root.Loaded?.Definition ?? root.LoadedDraft!.Value.Definition;

    public static void BindNow(KVRootNode root)
    {
        if (root.IsBound) return;
        var (overlay, definition) = root.Loaded ?? throw NotUsable(root, KVStateStatus.Empty);
        root.BindRuntime(new KVModelRoot(overlay), definition);
    }

    public static InvalidOperationException NotUsable(KVRootNode root, KVStateStatus status) => new(status switch
    {
        KVStateStatus.NeedsBase =>
            $"The draft '{root.GetType().Name}' is based on the commit '{root.LoadedDraft?.Stored.BaseCommitId}'. Attach the snapshot as it was then (TryAttachBase, AttachBase).",
        KVStateStatus.NeedsMigration when root.Loaded is { Overlay.IsDraft: true } =>
            $"The draft '{root.GetType().Name}' was stored before the newest migration. Move it onto the migrated aggregate (KVDocuments.MigrateDraftsAsync).",
        KVStateStatus.NeedsMigration =>
            $"'{root.GetType().Name}' has pending migrations. Run them (KVDocuments.MigrateAsync) and save the commits it returns.",
        KVStateStatus.FromNewerVersion =>
            $"'{root.GetType().Name}' last had the migration '{root.Loaded?.Overlay.Snapshot.LastMigration}', which is not registered. It was stored by a newer version of the application, or the migration was removed or renamed.",
        KVStateStatus.ReadyToBind => $"'{root.GetType().Name}' is not bound yet. Call Bind().",
        KVStateStatus.NeedsParent => $"'{root.GetType().Name}' inherits from a parent. Call Bind(parent).",
        KVStateStatus.Rebasing => $"The draft '{root.GetType().Name}' is being rebased. Finish the rebase (GetOverlay().FinishRebase()), then call Bind().",
        _ => $"'{root.GetType().Name}' holds no data. Create it with KVRootNode.CreateNew, or read it from JSON with options that AddKVState was called on.",
    });
}
