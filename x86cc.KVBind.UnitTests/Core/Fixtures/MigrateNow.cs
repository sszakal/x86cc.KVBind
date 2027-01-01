using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// Migrates one snapshot or draft and waits for it: migrating is always asynchronous, and most tests have nothing to wait for.
internal static class MigrateNow
{
    private const string Key = "aggregate";

    public static IReadOnlyList<KVCommit> Snapshot(KVSnapshot snapshot, KVNodeDefinition definition) =>
        KVMigrator.MigrateAsync(Key, snapshot, definition).GetAwaiter().GetResult();

    public static IReadOnlyList<KVCommit> Snapshot(KVSnapshot snapshot, IEnumerable<KVMigration> migrations) =>
        KVMigrator.MigrateBatchAsync([new KVMigrationSubject { Key = Key, Snapshot = snapshot }], migrations).GetAwaiter().GetResult()[0].Commits;

    public static KVDraftMigrationResult Draft(KVOverlay draft, KVSnapshot head, KVNodeDefinition definition, KVConflictResolution onConflict = KVConflictResolution.Theirs) =>
        KVMigrator.RebaseDraftsAsync([new KVDraftMigrationSubject { Key = Key, Draft = draft, Head = head }], definition, onConflict).GetAwaiter().GetResult()[0];

    public static KVDraftMigrationResult Draft(KVOverlay draft, KVSnapshot head, IEnumerable<KVMigration> migrations, KVConflictResolution onConflict = KVConflictResolution.Theirs) =>
        KVMigrator.RebaseDraftsAsync([new KVDraftMigrationSubject { Key = Key, Draft = draft, Head = head }], migrations, onConflict).GetAwaiter().GetResult()[0];
}
