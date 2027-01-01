using System;
using System.Collections.Generic;

namespace x86cc.KVBind.Core.Model;

public sealed class KVSnapshot
{
    // Identity (which stream this is) and the optimistic-concurrency token are consumer concerns — they
    // live on the consumer's wrapper, not here. The commit chain (LastCommitId) anchors the snapshot.
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    public Guid? LastCommitId { get; set; }

    public DateTimeOffset? LastCommitTimestamp { get; set; }

    // Audit, maintained as a derived projection of the commit log (first/last commit's who/when).
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;

    public string CreatedBy { get; set; } = string.Empty;

    public DateTimeOffset Modified { get; set; } = DateTimeOffset.UtcNow;

    public string ModifiedBy { get; set; } = string.Empty;

    // The id of the last migration the data had; null when it had none. Every migration registered after it is
    // pending. Advanced only by migration commits (see KVCommit.MigrationId); new data starts with the newest one.
    public string? LastMigration { get; set; }

    public KVDictionary Data { get; set; } = new();

    public KVSnapshot Clone()
    {
        return new KVSnapshot
        {
            Timestamp = this.Timestamp,
            LastCommitId = this.LastCommitId,
            LastCommitTimestamp = this.LastCommitTimestamp,
            Created = this.Created,
            CreatedBy = this.CreatedBy,
            Modified = this.Modified,
            ModifiedBy = this.ModifiedBy,
            LastMigration = this.LastMigration,
            Data = new KVDictionary(this.Data)
        };
    }

    public bool TryGet(string path, out KVValue? value)
    {
        return this.Data.TryGetValue(path, out value);
    }

    // Span overload for the allocation-free read path — probes Data via its Ordinal alternate lookup.
    public bool TryGet(ReadOnlySpan<char> path, out KVValue? value)
    {
        if (this.Data.TryGetValue(path, out var found))
        {
            value = found;
            return true;
        }

        value = null;
        return false;
    }

    public bool ContainsPathOrDescendant(string path) => this.Data.ContainsUnder(path);

    public void Apply(KVCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);

        if (commit.PreviousCommitId != this.LastCommitId)
        {
            throw new InvalidOperationException("Commit does not continue the snapshot commit chain.");
        }

        foreach (var (path, value) in commit.Changes)
        {
            // An object's marker comes before what is written beneath it (see KVDictionary.Enumerate).
            if (value == KVValue.Tombstone || value == KVValue.Replaced)
                this.Data.RemoveUnder(path);
            else
                this.Data[path] = value;
        }

        if (commit.MigrationId is not null)
            this.LastMigration = commit.MigrationId;

        this.LastCommitId = commit.CommitId;
        this.LastCommitTimestamp = commit.Timestamp;
        this.Modified = commit.Timestamp;
        this.ModifiedBy = commit.User;
        this.Timestamp = DateTimeOffset.UtcNow;
    }

    public void Apply(IEnumerable<KVCommit> commits)
    {
        ArgumentNullException.ThrowIfNull(commits);

        foreach (var commit in commits)
        {
            this.Apply(commit);
        }
    }

    internal void RestoreFrom(KVSnapshot copy)
    {
        this.Timestamp = copy.Timestamp;
        this.LastCommitId = copy.LastCommitId;
        this.LastCommitTimestamp = copy.LastCommitTimestamp;
        this.Created = copy.Created;
        this.CreatedBy = copy.CreatedBy;
        this.Modified = copy.Modified;
        this.ModifiedBy = copy.ModifiedBy;
        this.LastMigration = copy.LastMigration;
        this.Data = copy.Data;
    }
}
