using System;
using System.Text.Json.Serialization;

namespace x86cc.KVBind.Core.Model;

public sealed class KVCommit
{
    public Guid CommitId { get; set; } = Guid.NewGuid();

    public Guid? PreviousCommitId { get; set; }

    public string User { get; set; } = string.Empty;

    public DateTimeOffset Timestamp { get; set; }

    /// <summary>An optional short note on the commit, for people reading the history. It never affects the data.</summary>
    public string? Title { get; set; }

    /// <summary>An optional longer explanation of the commit. It never affects the data.</summary>
    public string? Description { get; set; }

    // The id of the migration this commit is the result of; it becomes the snapshot's LastMigration when applied,
    // even if Changes is empty. Null for every other commit.
    public string? MigrationId { get; set; }

    /// <summary>
    /// In the first commit of an aggregate: the last migration its data counted as having when it was created, so that
    /// the snapshot can be rebuilt from its commits (<see cref="KVSnapshot.FromCommits"/>). Null in every other commit,
    /// and when there were no migrations yet.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InitialMigration { get; set; }

    // Regular KVValue = upsert; KVValue.Tombstone = delete this path and its descendants;
    // KVValue.Replaced = delete what the object at this path held; what it holds now is beneath it in Changes.
    public KVDictionary Changes { get; set; } = new();
}
