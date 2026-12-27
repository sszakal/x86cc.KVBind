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
        object? Key { get; }

        // What the migration's prepare phase is shown for this run.
        KVMigrationSubject PrepareSubject { get; }

        // How many of the migrations the data has had so far.
        int CountApplied(KVMigrationList migrations);

        // How many of them it should have had in the end.
        int CountWanted(KVMigrationList migrations);

        void Apply(KVMigration migration, KVMigrationContext context);
    }

    /// <summary>
    /// Builds the ordered migration commits needed to bring <paramref name="snapshot"/> up to the newest
    /// registered migration. The snapshot is not mutated — apply the returned commits to advance it. A
    /// migration that produces no data change still yields a commit (empty <see cref="KVCommit.Changes"/>)
    /// so that it counts as done.
    /// </summary>
    public static IReadOnlyList<KVCommit> BuildCommits(
        KVSnapshot snapshot,
        IEnumerable<KVMigration> migrations,
        string user = MigrationUser,
        DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(migrations);

        // No definition here → no knowledge of inherited members, so nothing is stripped.
        return BuildCommitsCore(snapshot, new KVMigrationList(migrations), inheritedPrefixes: [], user, timestamp);
    }

    /// <summary>
    /// Builds the pending migration commits using the migrations registered on a root definition. Takes
    /// one lookup when nothing is pending, so migrations that already ran add no runtime cost as the list grows.
    /// </summary>
    public static IReadOnlyList<KVCommit> BuildCommits(
        KVSnapshot snapshot,
        KVNodeDefinition definition,
        string user = MigrationUser,
        DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(definition);

        // A child snapshot must not migrate its inherited members (always read from the parent).
        return BuildCommitsCore(snapshot, definition.MigrationList, definition.InheritedPrefixes, user, timestamp);
    }

    /// <summary>Builds the migration commits and applies them to <paramref name="snapshot"/> in place.</summary>
    public static IReadOnlyList<KVCommit> Migrate(
        KVSnapshot snapshot,
        IEnumerable<KVMigration> migrations,
        string user = MigrationUser,
        DateTimeOffset? timestamp = null)
    {
        var commits = BuildCommits(snapshot, migrations, user, timestamp);
        foreach (var commit in commits)
            snapshot.Apply(commit);
        return commits;
    }

    /// <summary>Applies the pending migrations registered on a root definition to <paramref name="snapshot"/>.</summary>
    public static IReadOnlyList<KVCommit> Migrate(
        KVSnapshot snapshot,
        KVNodeDefinition definition,
        string user = MigrationUser,
        DateTimeOffset? timestamp = null)
    {
        var commits = BuildCommits(snapshot, definition, user, timestamp);
        foreach (var commit in commits)
            snapshot.Apply(commit);
        return commits;
    }

    /// <summary>
    /// Migrates a batch of aggregates, each with its own pending migrations. For every migration, the async
    /// prepare phase (if any) runs once over just the subset that still needs it — so external data is fetched
    /// in one round-trip per migration, not per aggregate. Each subject's snapshot is advanced in place and its
    /// commits returned for persistence; subjects already current contribute no commits and trigger no prepare.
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

    // One snapshot's migration commits, built against a working copy so the snapshot itself is untouched.
    // An already-current snapshot is not even copied.
    private static IReadOnlyList<KVCommit> BuildCommitsCore(
        KVSnapshot snapshot,
        KVMigrationList migrations,
        IReadOnlyList<string> inheritedPrefixes,
        string user,
        DateTimeOffset? timestamp)
    {
        if (migrations.CountApplied(snapshot.LastMigration) == migrations.Count)
            return Array.Empty<KVCommit>();

        var run = new SnapshotMigrationRun(snapshot.Clone(), subject: null, inheritedPrefixes, user, timestamp ?? DateTimeOffset.UtcNow);
        RunMigrations([run], migrations);
        return run.Commits;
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

        await RunMigrationsAsync(runs, migrations, cancellationToken).ConfigureAwait(false);

        return runs
            .Select(run => new KVMigrationResult { Key = run.Subject!.Key, Commits = run.Commits })
            .ToList();
    }

    // ── The migration loop, shared by snapshots and drafts ────────────────────────────────────────────

    // Runs every pending migration over the runs, in order, without prepare phases.
    private static void RunMigrations<TRun>(IReadOnlyList<TRun> runs, KVMigrationList migrations)
        where TRun : IMigrationRun
    {
        foreach (var (migration, subset) in PendingMigrations(runs, migrations))
        {
            foreach (var run in subset)
                run.Apply(migration, KVMigrationContext.None);
        }
    }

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
            Changes = delta
        };
    }

    // A snapshot advanced in place: each migration becomes a commit chained off the previous one, applied so
    // the next migration builds against its output.
    private sealed class SnapshotMigrationRun(
        KVSnapshot working,
        KVMigrationSubject? subject,
        IReadOnlyList<string> inheritedPrefixes,
        string user,
        DateTimeOffset stamp) : IMigrationRun
    {
        public KVMigrationSubject? Subject => subject;

        public List<KVCommit> Commits { get; } = [];

        public object? Key => subject?.Key;

        public KVMigrationSubject PrepareSubject
            => subject ?? throw new InvalidOperationException("Prepare phases only run on the batch path.");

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
