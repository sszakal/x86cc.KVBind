using System.Text.Json;
using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;
using x86cc.KVBind.UnitTests.Core.Migrations;

namespace x86cc.KVBind.UnitTests.Core.Validation;

public enum OptionSize
{
    Small = 1,
    Large = 5,
}

// Fields whose values are objects, enums and lists of objects, stored as tokens. However they are written (the declared
// object, another one with its id, a token in a patch), stored, rebased or migrated, they read back as the declared objects.
public class RandomAllowedValueTests
{
    private static readonly string[] Plans = ["basic", "gold"];

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 200)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Values_ReadBackAsTheDeclaredObjects(int seed)
    {
        var random = new Random(seed);
        var snapshot = new KVSnapshot();
        var root = Open(KVOverlay.Create(snapshot, "ann"));
        var expected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (var step = 0; step < 40; step++)
        {
            Edit(root, random, expected);
            if (random.Next(5) == 0) root = Open(DraftScenarios.Reload(root.Model.Overlay));
            if (random.Next(8) == 0)
            {
                snapshot = DraftScenarios.Stored(root.Model.Overlay.Snapshot);
                snapshot.Apply(DraftScenarios.Stored(root.CommitAnything(DateTimeOffset.UnixEpoch)));
                root = Open(KVOverlay.Create(snapshot, "ann"));
            }

            Shown(root).Should().Equal(expected, "seed {0}, step {1}", seed, step);
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void AnyRebase_GivesTheChosenValues_AndOnlyAllowedOnes(int seed)
    {
        var random = new Random(seed);
        var committed = Edited(new KVSnapshot(), random, 10, out _);
        var target = committed;
        var commits = new List<KVCommit>();
        for (var count = random.Next(1, 4); count > 0; count--)
        {
            target = Edited(target, random, 4, out var commit);
            commits.Add(commit);
        }

        var root = Open(KVOverlay.Create(committed.Clone(), "ann"));
        for (var edits = 0; edits < 6; edits++) Edit(root, random, []);
        var draft = DraftScenarios.Reload(root.Model.Overlay);

        RebaseScenarios.RebaseAndCheckEveryDecision(draft, committed, target.Clone(), commits, random, seed);

        root = Open(draft);
        root.Validate().Errors.Should().BeEmpty("seed {0}", seed);
        foreach (var (path, value) in Shown(root).Where(entry => entry.Key.EndsWith("Extras", StringComparison.Ordinal)))
            value.Split(',').Should().OnlyHaveUniqueItems("seed {0}: {1}", seed, path).And.BeSubsetOf(Plans);
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void AMigration_MovesTokens_LikeAnyOtherValue(int seed)
    {
        var random = new Random(seed);
        var head = Edited(new KVSnapshot(), random, 10, out _);
        var root = Open(KVOverlay.Create(head.Clone(), "ann"));
        for (var edits = 0; edits < 6; edits++) Edit(root, random, []);
        var draft = DraftScenarios.Reload(root.Model.Overlay);
        var (before, draftBefore) = (Shown(Open(KVOverlay.Create(head.Clone(), "reader"))), Shown(root));
        var item = KVTarget.Root.Seg("Items").AnyItem();
        var migration = KVMigration.Define("v1", steps => steps
            .RenameField(item.Seg("Plan"), "NewPlan")
            .RenameField(item.Seg("Extras"), "NewExtras"));

        MigrateNow.Snapshot(head, [migration]);
        MigrateNow.Draft(draft, head, [migration]);

        Shown(Open(KVOverlay.Create(head, "reader"))).Should().Equal(Renamed(before), "seed {0}: the snapshot", seed);
        Shown(Open(draft)).Should().Equal(Renamed(draftBefore), "seed {0}: the draft", seed);
    }

    private static OptionRoot Open(KVOverlay overlay) => KVRootNode.Create<OptionRoot>(overlay, OptionRoot.Schema);

    private static KVSnapshot Edited(KVSnapshot from, Random random, int edits, out KVCommit commit)
    {
        var root = Open(KVOverlay.Create(from.Clone(), "bob"));
        for (; edits > 0; edits--) Edit(root, random, []);
        commit = DraftScenarios.Stored(root.CommitAnything(DateTimeOffset.UnixEpoch));
        var snapshot = from.Clone();
        snapshot.Apply(commit);
        return snapshot;
    }

    private static SortedDictionary<string, string> Renamed(SortedDictionary<string, string> shown) => new(
        shown.ToDictionary(entry => entry.Key.Replace("/Plan", "/NewPlan", StringComparison.Ordinal).Replace("/Extras", "/NewExtras", StringComparison.Ordinal), entry => entry.Value, StringComparer.Ordinal),
        StringComparer.Ordinal);

    // What the properties return, and that these are the declared objects themselves.
    private static SortedDictionary<string, string> Shown(OptionRoot root)
    {
        var shown = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in root.Items)
        {
            var path = "Items/" + item.ItemId();
            shown[path] = string.Empty;
            foreach (var (name, plan) in new[] { ("Plan", item.Plan), ("NewPlan", item.NewPlan) })
            {
                if (plan is null) continue;
                AwPlan.All.Should().Contain(declared => ReferenceEquals(declared, plan));
                shown[$"{path}/{name}"] = plan.Id;
            }

            foreach (var (name, extras) in new[] { ("Extras", item.Extras), ("NewExtras", item.NewExtras) })
            {
                if (extras is null || extras.Count == 0) continue;
                extras.Should().OnlyContain(plan => AwPlan.All.Any(declared => ReferenceEquals(declared, plan)));
                shown[$"{path}/{name}"] = string.Join(",", extras.Select(plan => plan.Id));
            }

            if (item.Size is { } size) shown[path + "/Size"] = size.ToString();
        }

        return shown;
    }

    private static void Edit(OptionRoot root, Random random, SortedDictionary<string, string> expected)
    {
        var id = "abc"[random.Next(3)].ToString();
        var path = "Items/" + id;
        if (root.Items.GetById(id) is not { } item)
        {
            root.Patch(KVPatchOperation.Add("/Items", new KVAddPatchPayload(id)));
            expected[path] = string.Empty;
            return;
        }

        var token = Plans[random.Next(2)];
        switch (random.Next(10))
        {
            case 0:
                item.Plan = token == "gold" ? AwPlan.Gold : AwPlan.Basic;
                expected[path + "/Plan"] = token;
                break;
            case 1:
                item.Plan = token == "gold" ? new AwGoldPlan() : new AwBasicPlan();
                expected[path + "/Plan"] = token;
                break;
            case 2:
                root.Patch(KVPatchOperation.Set($"/{path}/Plan", random.Next(2) == 0 ? token : JsonSerializer.SerializeToElement(token)));
                expected[path + "/Plan"] = token;
                break;
            case 3:
                item.Plan = null;
                expected.Remove(path + "/Plan");
                break;
            case 4:
                var size = random.Next(2) == 0 ? OptionSize.Small : OptionSize.Large;
                if (random.Next(2) == 0) item.Size = size;
                else root.Patch(KVPatchOperation.Set($"/{path}/Size", JsonSerializer.SerializeToElement(size == OptionSize.Small ? "S" : "L")));
                expected[path + "/Size"] = size.ToString();
                break;
            case 5:
                root.Patch(KVPatchOperation.Remove("/" + path));
                foreach (var key in expected.Keys.Where(key => key == path || key.StartsWith(path + "/", StringComparison.Ordinal)).ToList()) expected.Remove(key);
                break;
            case 6:
                root.Patch(KVPatchOperation.Unset($"/{path}/Extras"));
                expected.Remove(path + "/Extras");
                break;
            default:
                string[] tokens = random.Next(4) switch { 0 => ["basic"], 1 => ["gold"], 2 => ["gold", "basic"], _ => ["basic", "gold"] };
                if (random.Next(2) == 0) item.Extras = [.. tokens.Select(t => t == "gold" ? (AwPlan)new AwGoldPlan() : AwPlan.Basic)];
                else root.Patch(KVPatchOperation.Set($"/{path}/Extras", JsonSerializer.SerializeToElement(tokens)));
                expected[path + "/Extras"] = string.Join(",", tokens);
                break;
        }
    }
}

public partial class OptionRoot : KVRootNode
{
    public static KVNodeDefinition Schema { get; } = Build();

    [KVBind("Items")]
    public KVCollectionNode<OptionItem> Items { get; } = new();

    private static KVNodeDefinition Build()
    {
        var builder = new KVBindBuilder<OptionRoot>();
        builder.Collection(x => x.Items, items => items.Item<OptionItem>("ITEM", item =>
        {
            item.Field(x => x.Plan, f => f.AllowedValues(AwPlan.All, plan => plan!.Id));
            item.Field(x => x.NewPlan, f => f.AllowedValues(AwPlan.All, plan => plan!.Id));
            item.Field(x => x.Extras, f => f.AllowedElementValues(AwPlan.All, plan => plan.Id));
            item.Field(x => x.NewExtras, f => f.AllowedElementValues(AwPlan.All, plan => plan.Id));
            item.Field(x => x.Size, f => f.AllowedValue(OptionSize.Small, "S", "Small").AllowedValue(OptionSize.Large, "L", "Large"));
        }));
        return builder.Build();
    }
}

public partial class OptionItem : KVCollectionItemNode
{
    [KVBind("Plan")]
    public partial AwPlan? Plan { get; set; }

    [KVBind("NewPlan")]
    public partial AwPlan? NewPlan { get; set; }

    [KVBind("Extras")]
    public partial List<AwPlan>? Extras { get; set; }

    [KVBind("NewExtras")]
    public partial List<AwPlan>? NewExtras { get; set; }

    [KVBind("Size")]
    public partial OptionSize? Size { get; set; }
}
