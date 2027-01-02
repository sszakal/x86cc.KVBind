using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Drafts;

// Random work on a collection whose items have different types, and on fields that hold lists. Item ids come from
// a small set, so users often add, replace and remove the same ids, also with another type.
public class PolymorphicAndListScenarioTests
{
    private static readonly KVNodeDefinition Definition = BuildDefinition();

    private static readonly string[] Letters = ["a", "b", "c", "d", "e", "f"];

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 400)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void AnyRebase_GivesTheChosenSide_AndNeverMixesTheTypesOfAnItem(int seed)
    {
        var random = new Random(seed);
        var committed = Commit(Open(new KVSnapshot()), new KVSnapshot(), random, edits: 12).Snapshot;
        var target = committed.Clone();
        var commits = new List<KVCommit>();
        for (var i = random.Next(1, 4); i > 0; i--)
        {
            (target, var commit) = Commit(Open(target), target, random, random.Next(1, 8));
            commits.Add(commit);
        }

        var root = Open(committed);
        for (var edits = random.Next(1, 10); edits > 0; edits--) Edit(root, random);
        var draft = DraftScenarios.Reload(root.Model.Overlay);

        var result = RebaseScenarios.RebaseAndCheckEveryDecision(draft, committed, target, commits, random, seed);

        ShouldHoldOnlyFieldsOfItsType(result, $"seed {seed}");
        var after = draft.Snapshot.Clone();
        after.Apply(Open(draft).CommitAnything(DateTimeOffset.UtcNow));
        DraftScenarios.ShouldShow(DraftScenarios.View(after), result, $"seed {seed}: the commit holds what the draft showed");
    }

    // Typed properties, stored values and reported changes agree at every step, also after storing and reloading.
    [Theory]
    [MemberData(nameof(Seeds))]
    public void AnyEdits_KeepEveryItemOfOneType_AndReportTheSameChangesAsAFullWalk(int seed)
    {
        var random = new Random(seed);
        var snapshot = Commit(Open(new KVSnapshot()), new KVSnapshot(), random, edits: 8).Snapshot;
        var root = Open(snapshot);
        for (var step = 0; step < 25; step++)
        {
            Edit(root, random);
            var because = $"seed {seed}, step {step}";
            var view = DraftScenarios.View(root.Model.Overlay);
            DraftScenarios.ShouldListWhatItHolds(view, because);
            ShouldHoldOnlyFieldsOfItsType(view, because);
            foreach (var entry in root.Entries)
            {
                var path = $"Entries/{entry.ItemId()}";
                view[$"{path}/$type"].Value.Should().Be(entry is ScenarioBook ? "BOOK" : "TOOL", because);
                (entry.Labels ?? []).Should().Equal(view.GetValueOrDefault($"{path}/Labels")?.Value as string[] ?? [], because);
                if (entry is ScenarioBook book) (book.Scores ?? []).Should().Equal(view.GetValueOrDefault($"{path}/Scores")?.Value as List<int> ?? [], because);
            }

            Describe(root.GetAllChanges().Changes).Should().Equal(Describe(root.ComputeDeltas(string.Empty, isCollectionItem: false, changed: null).Flatten()), because);
            if (random.Next(5) == 0) root = Open(DraftScenarios.Reload(root.Model.Overlay));
        }
    }

    private static string[] Describe(IEnumerable<KVChangeDelta> changes) => [.. changes.Select(change => $"{change.ChangeType} {change.Path}")];

    private static void ShouldHoldOnlyFieldsOfItsType(Dictionary<string, KVValue> view, string because)
    {
        foreach (var (path, _) in view.Where(pair => pair.Key.StartsWith("Entries/", StringComparison.Ordinal) && pair.Key != "Entries/$items"))
        {
            var segments = path.Split('/');
            string[] allowed = view.GetValueOrDefault($"Entries/{segments[1]}/$type")?.Value switch
            {
                "BOOK" => ["$type", "Name", "Labels", "Pages", "Scores"],
                "TOOL" => ["$type", "Name", "Labels", "Weight", "Extras"],
                _ => [],
            };
            allowed.Should().Contain(segments[2], "{0} belongs to its item's type: {1}", path, because);
        }
    }

    private static (KVSnapshot Snapshot, KVCommit Commit) Commit(ScenarioShop root, KVSnapshot onto, Random random, int edits)
    {
        for (; edits > 0; edits--) Edit(root, random);
        var commit = DraftScenarios.Stored(root.CommitAnything(DateTimeOffset.UtcNow));
        var snapshot = onto.Clone();
        snapshot.Apply(commit);
        return (snapshot, commit);
    }

    private static void Edit(ScenarioShop root, Random random)
    {
        var ids = root.Entries.GetActiveItemIds();
        if (ids.Count == 0 || random.Next(5) == 0)
        {
            var id = $"i{random.Next(5)}";
            if (!ids.Contains(id, StringComparer.Ordinal)) root.Patch(KVPatchOperation.Add("/Entries", new KVAddPatchPayload(id, Type(random))));
            return;
        }

        var picked = ids[random.Next(ids.Count)];
        var item = root.Entries.GetById(picked)!;
        var path = $"/Entries/{picked}";
        switch (random.Next(12))
        {
            case 0: root.Tags = [.. ChangeList(root.Tags ?? [], random)]; break;
            case 1 or 2: root.Patch(KVPatchOperation.Set($"{path}/Labels", ChangeList(item.Labels ?? [], random).ToArray())); break;
            case 3: root.Patch(KVPatchOperation.Set($"{path}/Name", Letters[random.Next(3)])); break;
            case 4: root.Patch(KVPatchOperation.Remove(path)); break;
            case 5: root.Patch(KVPatchOperation.Move(path, random.Next(ids.Count))); break;
            case 6: root.Patch(KVPatchOperation.Discard(path)); break;
            case 7: root.Patch(KVPatchOperation.Reset(path)); break;
            case 8: // replaced under the same id, often by another type
                root.Patch(KVPatchOperation.Remove(path), KVPatchOperation.Add("/Entries", new KVAddPatchPayload(picked, Type(random))));
                break;
            default: EditOwnFields(root, item, path, random); break;
        }
    }

    private static void EditOwnFields(ScenarioShop root, ScenarioEntry item, string path, Random random)
    {
        if (item is ScenarioBook book)
        {
            if (random.Next(2) == 0) book.Pages = random.Next(4);
            else book.Scores = ChangeList(book.Scores ?? [], random, () => random.Next(6));
            return;
        }

        var tool = (ScenarioTool)item;
        if (random.Next(2) == 0) tool.Weight = random.Next(4);
        else if (tool.Extras.GetById("x") is null) root.Patch(KVPatchOperation.Add($"{path}/Extras", new KVAddPatchPayload("x")), KVPatchOperation.Set($"{path}/Extras/x/Text", Letters[random.Next(3)]));
        else root.Patch(random.Next(2) == 0 ? KVPatchOperation.Remove($"{path}/Extras/x") : KVPatchOperation.Set($"{path}/Extras/x/Text", Letters[random.Next(3)]));
    }

    private static string Type(Random random) => random.Next(2) == 0 ? "BOOK" : "TOOL";

    private static List<string> ChangeList(IEnumerable<string> list, Random random) => ChangeList(list, random, () => Letters[random.Next(Letters.Length)]);

    // Adds, removes, reorders or empties; now and then an element twice, which cannot be merged as a set.
    private static List<T> ChangeList<T>(IEnumerable<T> list, Random random, Func<T> element)
    {
        var changed = list.ToList();
        for (var changes = random.Next(1, 4); changes > 0; changes--)
        {
            var kind = random.Next(12);
            if (kind < 7)
            {
                var added = element();
                if (!changed.Contains(added) || kind == 0) changed.Insert(random.Next(2) == 0 ? changed.Count : random.Next(changed.Count + 1), added);
            }
            else if (kind < 10 && changed.Count > 0)
            {
                changed.RemoveAt(random.Next(changed.Count));
            }
            else if (kind == 10)
            {
                changed.Reverse();
            }
            else
            {
                changed.Clear();
            }
        }

        return changed;
    }

    private static ScenarioShop Open(KVSnapshot snapshot) => Open(KVOverlay.Create(snapshot.Clone(), "user"));

    private static ScenarioShop Open(KVOverlay overlay) => KVRootNode.Create<ScenarioShop>(overlay, Definition);

    private static KVNodeDefinition BuildDefinition()
    {
        static void Shared<T>(KVBindBuilder<T> entry)
            where T : ScenarioEntry
        {
            entry.Field(x => x.Name);
            entry.Field(x => x.Labels);
        }

        var shop = new KVBindBuilder<ScenarioShop>();
        shop.Field(x => x.Tags);
        shop.Collection(x => x.Entries, entries =>
        {
            entries.Item<ScenarioBook>("BOOK", book =>
            {
                Shared(book);
                book.Field(x => x.Pages);
                book.Field(x => x.Scores);
            });
            entries.Item<ScenarioTool>("TOOL", tool =>
            {
                Shared(tool);
                tool.Field(x => x.Weight);
                tool.Collection(x => x.Extras, extras => extras.Item<ScenarioExtra>(extra => extra.Field(x => x.Text)));
            });
        });
        return shop.Build();
    }
}

public partial class ScenarioShop : KVRootNode
{
    [KVBind("Tags")]
    public partial string[]? Tags { get; set; }

    [KVBind("Entries")]
    public KVCollectionNode<ScenarioEntry> Entries { get; } = new();
}

public partial class ScenarioEntry : KVCollectionItemNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }

    [KVBind("Labels")]
    public partial string[]? Labels { get; set; }
}

public partial class ScenarioBook : ScenarioEntry
{
    [KVBind("Pages")]
    public partial int? Pages { get; set; }

    [KVBind("Scores")]
    public partial List<int>? Scores { get; set; }
}

public partial class ScenarioTool : ScenarioEntry
{
    [KVBind("Weight")]
    public partial int? Weight { get; set; }

    [KVBind("Extras")]
    public KVCollectionNode<ScenarioExtra> Extras { get; } = new();
}

public partial class ScenarioExtra : KVCollectionItemNode
{
    [KVBind("Text")]
    public partial string? Text { get; set; }
}
