using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core.Serialization;

/// <summary>Migrating documents that hold a state.</summary>
public static class KVDocuments
{
    /// <summary>
    /// Runs the pending migrations of the documents' states and binds them. A migration with a <c>Prepare</c> phase
    /// prepares once for all documents that need it. Pass a child together with its parent, and bind the child to it
    /// afterwards; a child's own data is migrated here, what it inherits with the parent. Returns every document with its
    /// commits, in the order given, to be saved together. When it fails, no state has changed.
    /// A state from a newer version of the application is left alone.
    /// </summary>
    /// <exception cref="InvalidOperationException">A state is a draft (see <see cref="MigrateDraftsAsync"/>) or holds no data.</exception>
    public static async Task<IReadOnlyList<KVMigratedDocument<TDocument>>> MigrateAsync<TDocument>(
        IReadOnlyList<TDocument> documents,
        CancellationToken cancellationToken = default)
        where TDocument : IKVDocument
    {
        ArgumentNullException.ThrowIfNull(documents);
        foreach (var state in documents.Select(document => document.State))
        {
            var status = state.GetStatus();
            if (status == KVStateStatus.Empty || (status == KVStateStatus.NeedsMigration && state.GetOverlay().IsDraft))
                throw KVStateBinder.NotUsable(state, status);
        }

        // On copies, so that states of several models change together or not at all.
        var work = documents.Select(document => (document.State, Subject: new KVMigrationSubject { Key = document.Key, Snapshot = document.State.GetOverlay().Snapshot.Clone() })).ToList();
        var commits = new Dictionary<KVMigrationSubject, IReadOnlyList<KVCommit>>(ReferenceEqualityComparer.Instance);
        foreach (var model in work.Where(entry => entry.State.GetStatus() != KVStateStatus.FromNewerVersion).GroupBy(entry => KVStateBinder.DefinitionOf(entry.State), entry => entry.Subject))
        {
            var subjects = model.ToList();
            var results = await KVMigrator.MigrateBatchAsync(subjects, model.Key, cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var (subject, result) in subjects.Zip(results)) commits[subject] = result.Commits;
        }

        var replaced = new Dictionary<KVMigrationSubject, KVSnapshot?>(ReferenceEqualityComparer.Instance);
        foreach (var (state, subject) in work.Where(entry => entry.State.GetStatus() == KVStateStatus.NeedsMigration))
        {
            replaced[subject] = KVStateExtensions.Replaceable(state.GetOverlay().Snapshot);
            state.GetOverlay().Reset(subject.Snapshot);
            if (state.GetStatus() == KVStateStatus.ReadyToBind) KVStateBinder.BindNow(state);
        }

        return documents.Zip(work, (document, entry) => new KVMigratedDocument<TDocument>(document, commits.GetValueOrDefault(entry.Subject, [])) { Replaced = replaced.GetValueOrDefault(entry.Subject) }).ToList();
    }

    /// <summary>
    /// Moves drafts of one aggregate that were stored before the newest migrations onto its migrated document, and binds
    /// them. Conflicts with what was committed meanwhile are resolved with <paramref name="onConflict"/> and listed in
    /// the results, which are in the order of the drafts. For drafts of many aggregates at once, see
    /// <see cref="KVMigrator.RebaseDraftsAsync(IReadOnlyList{KVDraftMigrationSubject}, KVNodeDefinition, KVConflictResolution, CancellationToken)"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">A state is no draft of this model, or the document is not migrated and bound.</exception>
    public static async Task<IReadOnlyList<KVDraftMigrationResult>> MigrateDraftsAsync(
        IKVDocument committed,
        IReadOnlyList<KVRootNode> drafts,
        KVConflictResolution onConflict = KVConflictResolution.Theirs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(committed);
        ArgumentNullException.ThrowIfNull(drafts);
        var head = KVStateBinder.RequireCommitted(committed.State);
        var definition = committed.State.Definition;
        foreach (var draft in drafts)
        {
            if (!draft.GetOverlay().IsDraft || !ReferenceEquals(KVStateBinder.DefinitionOf(draft), definition))
                throw new InvalidOperationException($"This '{draft.GetType().Name}' is no draft of '{committed.State.GetType().Name}' '{committed.Key}'.");
        }

        var subjects = drafts.Select(draft => new KVDraftMigrationSubject { Key = committed.Key, Draft = draft.GetOverlay(), Head = head.Snapshot }).ToList();
        var results = await KVMigrator.RebaseDraftsAsync(subjects, definition, onConflict, cancellationToken).ConfigureAwait(false);
        foreach (var (draft, result) in drafts.Zip(results))
        {
            if (draft.GetStatus() is not (KVStateStatus.ReadyToBind or KVStateStatus.NeedsParent)) continue;

            draft.Bind(head.InheritedSource);
            if (result.Outcome == KVDraftMigrationOutcome.Rebased) draft.Recompute();
        }

        return results;
    }
}
