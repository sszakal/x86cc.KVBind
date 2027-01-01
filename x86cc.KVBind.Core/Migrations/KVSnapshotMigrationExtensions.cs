using System;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core.Migrations;

public static class KVSnapshotMigrationExtensions
{
    /// <summary>
    /// Mints a new, empty snapshot that counts as fully migrated — the blessed way to create a brand-new aggregate, so
    /// it is born in the newest layout. Set audit fields on the result.
    /// </summary>
    public static KVSnapshot NewSnapshot(this KVNodeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return new KVSnapshot { LastMigration = definition.LastMigration };
    }

    /// <summary>
    /// Marks a freshly-created snapshot as fully migrated, for data that is already in the newest layout (for example
    /// imported). Without this every registered migration would run on it.
    /// </summary>
    public static KVSnapshot MarkAsMigrated(this KVSnapshot snapshot, KVNodeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(definition);
        snapshot.LastMigration = definition.LastMigration;
        return snapshot;
    }

    /// <summary>
    /// Whether the last migration the snapshot had is not registered: a newer version of the application stored it, or the
    /// migration was removed or renamed. This version does not know the layout of the data.
    /// </summary>
    public static bool IsFromNewerVersion(this KVSnapshot snapshot, KVNodeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(definition);
        return !definition.MigrationList.Knows(snapshot.LastMigration);
    }

    /// <summary>
    /// Whether migrations were registered after the last one the snapshot had. Throws when that one is not registered (see <see cref="IsFromNewerVersion"/>):
    /// the data was stored by a newer version of the application, or the migration was removed or renamed.
    /// </summary>
    public static bool HasPendingMigrations(this KVSnapshot snapshot, KVNodeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(definition);
        return definition.MigrationList.CountApplied(snapshot.LastMigration) < definition.MigrationList.Count;
    }
}
