using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core.Migrations;

/// <summary>
/// Turns pending migrations into migration commits. Each migration registered after the snapshot's
/// <see cref="KVSnapshot.LastMigration"/> produces one commit, in the order of registration, each chained off the
/// previous (so a later migration sees the earlier one's result).
/// </summary>
public static partial class KVMigrator
{
    public const string MigrationUser = "system:migration";

    // One participant in a migration run: data that advances migration by migration under one context.
    private interface IMigrationRun
    {
        object Key { get; }

        // What the migration's prepare phase is shown for this run.
        KVMigrationSubject PrepareSubject { get; }

        // How many of the migrations the data has had so far.
        int CountApplied(KVMigrationList migrations);

        // How many of them it should have had in the end.
        int CountWanted(KVMigrationList migrations);

        void Apply(KVMigration migration, KVMigrationContext context);
    }

    /// <summary>
    /// Applies the pending migrations registered on a root definition to <paramref name="snapshot"/> in place and returns
    /// their commits, to be saved with it; empty when it is current. <paramref name="key"/> is the aggregate's id, by
    /// which a migration's prepare phase looks up its data. A migration that changes nothing still yields a commit, so
    /// that it counts as done. To see what migrations would do, run them on a <see cref="KVSnapshot.Clone"/>.
    /// </summary>
    public static async Task<IReadOnlyList<KVCommit>> MigrateAsync(
        object key,
        KVSnapshot snapshot,
        KVNodeDefinition definition,
        string user = MigrationUser,
        DateTimeOffset? timestamp = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(snapshot);
        var results = await MigrateBatchAsync([new KVMigrationSubject { Key = key, Snapshot = snapshot }], definition, user, timestamp, cancellationToken).ConfigureAwait(false);
        return results[0].Commits;
    }

    /// <summary>
    /// Migrates a batch of aggregates, each with its own pending migrations. For every migration, the async
    /// prepare phase (if any) runs once over just the subset that still needs it — so external data is fetched
    /// in one round-trip per migration, not per aggregate. Each subject's snapshot is advanced in place and its
    /// commits returned for persistence; subjects already current contribute no commits and trigger no prepare. When a
    /// migration fails, every snapshot is as it was.
    /// </summary>
    public static Task<IReadOnlyList<KVMigrationResult>> MigrateBatchAsync(
        IReadOnlyList<KVMigrationSubject> subjects,
        IEnumerable<KVMigration> migrations,
        string user = MigrationUser,
        DateTimeOffset? timestamp = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(migrations);

        // No definition here → nothing is stripped.
        return MigrateBatchCoreAsync(subjects, new KVMigrationList(migrations), inheritedPrefixes: [], user, timestamp, cancellationToken);
    }

    /// <summary>
    /// Batch-migrates using the migrations registered on a root definition. Starts at the first migration any of the
    /// batch still needs, so a batch without pending migrations does no per-migration work.
    /// </summary>
    public static Task<IReadOnlyList<KVMigrationResult>> MigrateBatchAsync(
        IReadOnlyList<KVMigrationSubject> subjects,
        KVNodeDefinition definition,
        string user = MigrationUser,
        DateTimeOffset? timestamp = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(definition);

        return MigrateBatchCoreAsync(subjects, definition.MigrationList, definition.InheritedPrefixes, user, timestamp, cancellationToken);
    }

    // True when a snapshot carries the child mark (its inherited members are owned by the parent).
    private static bool IsChild(KVSnapshot snapshot) => snapshot.Data.ContainsKey(KVOverlay.ChildMarkKey);

    // Drops every delta key under an inherited prefix — a child must never migrate (e.g. backfill) the
    // fields it always reads from its parent. No-op when the list is empty (master, or definition-less call).
    private static void StripInheritedPaths(KVDictionary delta, IReadOnlyList<string> inheritedPrefixes)
    {
        if (inheritedPrefixes.Count == 0 || delta.Count == 0)
            return;

        foreach (var key in delta.Keys.ToList())
        {
            foreach (var prefix in inheritedPrefixes)
            {
                if (KVPath.IsSameOrDescendant(key, prefix))
                {
                    delta.Remove(key);
                    break;
                }
            }
        }
    }

    private static async Task<IReadOnlyList<KVMigrationResult>> MigrateBatchCoreAsync(
        IReadOnlyList<KVMigrationSubject> subjects,
        KVMigrationList migrations,
        IReadOnlyList<string> inheritedPrefixes,
        string user,
        DateTimeOffset? timestamp,
        CancellationToken cancellationToken)
    {
        var stamp = timestamp ?? DateTimeOffset.UtcNow;
        var runs = subjects
            .Select(subject => new SnapshotMigrationRun(subject.Snapshot, subject, inheritedPrefixes, user, stamp))
            .ToList();

        // A later migration can fail, for example while it prepares. The commits of those that ran would be lost then, so
        // the snapshots go back to where they were.
        var before = subjects.Select(subject => subject.Snapshot.Clone()).ToList();
        var isDone = false;
        try
        {
            await RunMigrationsAsync(runs, migrations, cancellationToken).ConfigureAwait(false);
            isDone = true;
        }
        finally
        {
            for (var i = 0; !isDone && i < before.Count; i++) subjects[i].Snapshot.RestoreFrom(before[i]);
        }

        return runs
            .Select(run => new KVMigrationResult { Key = run.PrepareSubject.Key, Commits = run.Commits })
            .ToList();
    }

    // ── The migration loop, shared by snapshots and drafts ────────────────────────────────────────────

    // Runs every pending migration over the runs, in order. A migration's prepare phase runs once
    // over just the runs that still need it, and they share what it returns.
    private static async Task RunMigrationsAsync<TRun>(IReadOnlyList<TRun> runs, KVMigrationList migrations, CancellationToken cancellationToken)
        where TRun : IMigrationRun
    {
        foreach (var (migration, subset) in PendingMigrations(runs, migrations))
        {
            var prepared = migration.Prepare is null
                ? null
                : await migration.Prepare(subset.Select(run => run.PrepareSubject).ToList(), cancellationToken).ConfigureAwait(false);

            foreach (var run in subset)
                run.Apply(migration, new KVMigrationContext(run.Key, prepared));
        }
    }

    // Each migration that some run still needs, with those runs, from the first pending one on. Lazy: how far a run is
    // is asked after the previous migration was applied to it.
    private static IEnumerable<(KVMigration Migration, List<TRun> Subset)> PendingMigrations<TRun>(IReadOnlyList<TRun> runs, KVMigrationList migrations)
        where TRun : IMigrationRun
    {
        if (runs.Count == 0)
            yield break;

        for (var position = runs.Min(run => run.CountApplied(migrations)); position < migrations.Count; position++)
        {
            var subset = runs.Where(run => run.CountApplied(migrations) <= position && position < run.CountWanted(migrations)).ToList();
            if (subset.Count > 0)
                yield return (migrations[position], subset);
        }
    }

    // One migration's delta over the given data: every step reads the same (pre-migration) source. For a
    // child, writes under an inherited prefix are dropped.
    private static KVDictionary BuildDelta(
        KVSnapshot working,
        KVMigration migration,
        KVMigrationContext context,
        IReadOnlyList<string> inheritedPrefixes)
    {
        var delta = new KVDictionary();
        foreach (var step in migration.Steps)
            step.BuildInto(working.Data, delta, context);

        StripInheritedPaths(delta, IsChild(working) ? inheritedPrefixes : []);
        return delta;
    }

    // The migration commit continuing the working snapshot's chain.
    private static KVCommit CreateCommit(KVSnapshot working, KVMigration migration, KVDictionary delta, string user, DateTimeOffset stamp)
    {
        return new KVCommit
        {
            CommitId = Guid.NewGuid(),
            PreviousCommitId = working.LastCommitId,
            User = user,
            Timestamp = stamp,
            Title = $"Migration: {migration.Id}",
            Description = migration.Description,
            MigrationId = migration.Id,
            InitialMigration = working.InitialMigration,
            Changes = delta
        };
    }

    // A snapshot advanced in place: each migration becomes a commit chained off the previous one, applied so
    // the next migration builds against its output.
    private sealed class SnapshotMigrationRun(
        KVSnapshot working,
        KVMigrationSubject subject,
        IReadOnlyList<string> inheritedPrefixes,
        string user,
        DateTimeOffset stamp) : IMigrationRun
    {
        public List<KVCommit> Commits { get; } = [];

        public object Key => subject.Key;

        public KVMigrationSubject PrepareSubject => subject;

        public int CountApplied(KVMigrationList migrations) => migrations.CountApplied(working.LastMigration);

        public int CountWanted(KVMigrationList migrations) => migrations.Count;

        public void Apply(KVMigration migration, KVMigrationContext context)
        {
            var delta = BuildDelta(working, migration, context, inheritedPrefixes);
            var commit = CreateCommit(working, migration, delta, user, stamp);
            working.Apply(commit);
            this.Commits.Add(commit);
        }
    }
}
