using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Migrations;

public class MigrationTargetTests
{
    [Fact]
    public void ACommonBeginning_CanBeUsedForSeveralSteps()
    {
        var snapshot = new KVSnapshot();
        snapshot.Data["Parts/$items"] = KVValue.FromObject(new[] { "a", "b" });
        snapshot.Data["Parts/a/$type"] = "BOLT";
        snapshot.Data["Parts/a/Name"] = "first";
        snapshot.Data["Parts/a/Old"] = "x";
        snapshot.Data["Parts/b/$type"] = "NUT";
        snapshot.Data["Parts/b/Name"] = "second";
        snapshot.Data["Parts/b/Old"] = "x";
        var part = KVTarget.Root.Seg("Parts").AnyItem();
        var nut = part.OfType("NUT");

        var migration = KVMigration.Define("v1", steps => steps
            .RenameField(part.Seg("Name"), "Label")
            .Remove(nut.Seg("Old"))
            .Backfill(part.Seg("Added"), _ => "new"));
        MigrateNow.Snapshot(snapshot, [migration]);

        InlineSnapshot.Validate(KVText.Of(snapshot.Data), """
            Parts/$items: ["a","b"]
            Parts/a/$type: "BOLT"
            Parts/a/Added: "new"
            Parts/a/Label: "first"
            Parts/a/Old: "x"
            Parts/b/$type: "NUT"
            Parts/b/Added: "new"
            Parts/b/Label: "second"
            """);
    }
}
