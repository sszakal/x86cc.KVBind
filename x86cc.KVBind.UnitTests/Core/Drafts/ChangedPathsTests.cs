using System.Globalization;
using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Drafts;

// GetAllChanges only enters the subtrees the draft touched. These tests hold it against the walk over the
// whole aggregate, on a recursive model with groups, collections and nested nodes.
public class ChangedPathsTests
{
    internal static readonly KVNodeDefinition Definition = BuildDefinition();

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 60)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void AnyDraft_ReportsTheSameChangesAsAFullWalk(int seed)
    {
        var random = new Random(seed);
        var root = CommittedTree();
        for (var step = 0; step < 25; step++)
        {
            Edit(root, random);
            AssertSameAsFullWalk(root, $"seed {seed}, step {step}");
        }
    }

    // Properties look a field up by parent and name; it must see the same draft as the full path does,
    // deleted ancestors included.
    [Theory]
    [MemberData(nameof(Seeds))]
    public void AFieldLookedUpByItsParts_ReadsTheSameAsByItsPath(int seed)
    {
        var random = new Random(seed);
        var root = CommittedTree();
        var overlay = root.Model.Overlay;
        var paths = overlay.Snapshot.Data.Keys.ToHashSet(StringComparer.Ordinal);
        var fields = paths.ToArray(); // removing an object here would leave the bound root listing it

        // Remembered across the edits, as a bound object does.
        var places = new Dictionary<string, (KVDictionary.Place? Draft, KVDictionary.Place? Snapshot)>(StringComparer.Ordinal);
        for (var step = 0; step < 25; step++)
        {
            Edit(root, random);
            if (step % 5 == 0) overlay.Remove(fields[random.Next(fields.Length)]);
            paths.UnionWith(overlay.Changes.Keys);
            foreach (var path in paths)
            {
                var slash = path.LastIndexOf('/');
                var parent = slash < 0 ? string.Empty : path[..slash];
                var (draft, committed) = places.GetValueOrDefault(parent);
                var found = overlay.TryGet(parent, path.AsSpan(slash + 1), ref draft, ref committed, out var byParts);
                places[parent] = (draft, committed);

                found.Should().Be(overlay.TryGet(path, out var byPath), path);
                byParts.Should().BeSameAs(byPath, path);
                overlay.TryGet(path.AsSpan(), out var bySpan).Should().Be(found, path);
                bySpan.Should().BeSameAs(byPath, path);
            }
        }
    }

    [Theory]
    [InlineData("Info")]
    [InlineData("Parts")]
    [InlineData("Parts/a/Info")]
    [InlineData("Parts/a/Detail")]
    [InlineData("Parts/a/Detail/Parts")]
    [InlineData("Parts/a")]
    public void AWholeSubtreeRemovedInTheOverlay_ReportsTheSameChangesAsAFullWalk(string path)
    {
        var overlay = KVOverlay.Create(CommittedTree().Model.Overlay.Snapshot, "bob");
        overlay.Remove(path);

        AssertSameAsFullWalk(KVRootNode.Create<ChangedRoot>(overlay, Definition), path);
    }

    // The deletion is recorded on the group alone; the fields and items beneath it are still reported.
    [Fact]
    public void AGroupRemovedInTheOverlay_ReportsTheItemsItHeld()
    {
        var overlay = KVOverlay.Create(CommittedTree().Model.Overlay.Snapshot, "bob");
        overlay.Remove("Info");

        var root = KVRootNode.Create<ChangedRoot>(overlay, Definition);

        Describe(root.GetAllChanges().Changes).Should().Equal("Removed Info/Code", "Removed Info/Notes/n1");
    }

    [Fact]
    public void ChangesInDifferentBranches_AreAllReported()
    {
        var root = CommittedTree();

        root.Patch(
            KVPatchOperation.Set("/Title", "new"),
            KVPatchOperation.Set("/Info/Code", "new"),
            KVPatchOperation.Set("/Parts/a/Detail/Parts/a1/Info/Code", "new"),
            KVPatchOperation.Remove("/Parts/b"),
            KVPatchOperation.Init("/Parts/c/Detail", "LEAF"));

        Describe(root.GetAllChanges().Changes).Should().BeEquivalentTo(
            "Updated Title",
            "Updated Info/Code",
            "Updated Parts/a/Detail/Parts/a1/Info/Code",
            "Removed Parts/b",
            "Updated Parts/c/Detail");
    }

    // CommittedTree has the parts a, b and c, in that order.
    [Theory]
    [InlineData("MOVE c 0", "Reordered Parts")]
    [InlineData("MOVE c 0, MOVE c 2", "")]
    [InlineData("REMOVE b", "Removed Parts/b")]
    [InlineData("ADD d, MOVE d 0", "Added Parts/d")]
    [InlineData("REMOVE b, MOVE c 0", "Reordered Parts, Removed Parts/b")]
    public void OnlyANewOrderOfTheItemsThatWereThere_IsReportedAsReordered(string edits, string expected)
    {
        var root = CommittedTree();
        root.Parts.GetActiveItemIds().Should().Equal("a", "b", "c");

        foreach (var edit in edits.Split(", ").Select(edit => edit.Split(' ')))
        {
            root.Patch(edit[0] switch
            {
                "MOVE" => KVPatchOperation.Move($"/Parts/{edit[1]}", int.Parse(edit[2], CultureInfo.InvariantCulture)),
                "REMOVE" => KVPatchOperation.Remove($"/Parts/{edit[1]}"),
                _ => KVPatchOperation.Add("/Parts", new KVAddPatchPayload(edit[1])),
            });
        }

        Describe(root.GetAllChanges().Changes).Should().BeEquivalentTo(expected.Split(", ", StringSplitOptions.RemoveEmptyEntries));
        AssertSameAsFullWalk(root, edits);
    }

    [Fact]
    public void ANewOrderDeepInTheTree_IsReportedAtItsCollection()
    {
        var root = CommittedTree();
        root.Patch(KVPatchOperation.Move("/Parts/a/Detail/Parts/a2", 0));

        Describe(root.GetAllChanges().Changes).Should().Equal("Reordered Parts/a/Detail/Parts");
    }

    [Fact]
    public void AnUntouchedDraft_HasNoChanges() => CommittedTree().GetAllChanges().Changes.Should().BeEmpty();

    // Three parts, each an assembly of two parts, each of those an assembly of one: committed and rebound.
    internal static ChangedRoot CommittedTree()
    {
        var root = KVRootNode.CreateNew<ChangedRoot>(KVOverlay.Create(new KVSnapshot(), "alice"), Definition);
        root.Title = "title";
        root.Info.Code = "code";
        root.Info.Notes.Create("n1").Text = "note";
        foreach (var id in new[] { "a", "b", "c" })
        {
            AddAssembly(root, "/Parts", id);
            foreach (var child in new[] { $"{id}1", $"{id}2" })
            {
                AddAssembly(root, $"/Parts/{id}/Detail/Parts", child);
                AddAssembly(root, $"/Parts/{id}/Detail/Parts/{child}/Detail/Parts", $"{child}x");
            }
        }

        var snapshot = root.Model.Overlay.Snapshot.Clone();
        snapshot.Apply(root.CreateCommit(DateTimeOffset.UtcNow));
        return KVRootNode.Create<ChangedRoot>(KVOverlay.Create(snapshot, "bob"), Definition);
    }

    // One random edit at a random depth.
    internal static void Edit(ChangedRoot root, Random random)
    {
        var collection = "/Parts";
        var parts = root.Parts;
        while (true)
        {
            var ids = parts.GetActiveItemIds();
            if (ids.Count == 0 || random.Next(8) == 0)
            {
                root.Patch(KVPatchOperation.Add(collection, new KVAddPatchPayload($"n{random.Next(1_000_000)}")));
                return;
            }

            var id = ids[random.Next(ids.Count)];
            var part = parts.GetById(id)!;
            var path = $"{collection}/{id}";
            if (part.Detail is ChangedAssembly assembly && random.Next(3) > 0)
            {
                parts = assembly.Parts;
                collection = $"{path}/Detail/Parts";
                continue;
            }

            root.Patch(random.Next(11) switch
            {
                0 => KVPatchOperation.Set($"{path}/Name", $"v{random.Next(3)}"),
                1 => KVPatchOperation.Set($"{path}/Name", id), // often back to the committed value
                2 => KVPatchOperation.Set($"{path}/Info/Code", $"v{random.Next(3)}"),
                3 => KVPatchOperation.Unset($"{path}/Name"),
                4 => KVPatchOperation.Remove(path),
                5 => KVPatchOperation.Move(path, random.Next(ids.Count)),
                6 => KVPatchOperation.Init($"{path}/Detail", "ASSEMBLY"),
                7 => KVPatchOperation.Init($"{path}/Detail", "LEAF"),
                8 when part.Detail is not null => KVPatchOperation.Drop($"{path}/Detail"),
                9 => KVPatchOperation.Reset(path),
                _ => KVPatchOperation.Discard(path),
            });
            return;
        }
    }

    private static void AssertSameAsFullWalk(ChangedRoot root, string because)
    {
        var changes = Describe(root.GetAllChanges().Changes);
        var all = Describe(root.ComputeDeltas(string.Empty, isCollectionItem: false, changed: null).Flatten());
        changes.Should().Equal(all, because);
    }

    private static string[] Describe(IEnumerable<KVChangeDelta> changes) =>
        [.. changes.Select(change => $"{change.ChangeType} {change.Path}")];

    private static void AddAssembly(ChangedRoot root, string collection, string id) => root.Patch(
        KVPatchOperation.Add(collection, new KVAddPatchPayload(id)),
        KVPatchOperation.Set($"{collection}/{id}/Name", id),
        KVPatchOperation.Set($"{collection}/{id}/Info/Code", id),
        KVPatchOperation.Init($"{collection}/{id}/Detail", "ASSEMBLY"));

    private static KVNodeDefinition BuildDefinition()
    {
        var assembly = new KVBindBuilder<ChangedAssembly>();

        void Part(KVBindBuilder<ChangedPart> part)
        {
            part.Field(x => x.Name);
            part.FieldGroup(x => x.Info, info => info.Field(x => x.Code));
            part.NestedNode(x => x.Detail, detail => detail
                .Bind<ChangedAssembly>("ASSEMBLY", assembly.SelfReference)
                .Bind<ChangedLeaf>("LEAF", leaf => leaf.Field(x => x.Supplier)));
        }

        assembly.Collection(x => x.Parts, parts => parts.Item<ChangedPart>(Part));
        assembly.Build();

        var root = new KVBindBuilder<ChangedRoot>();
        root.Field(x => x.Title);
        root.FieldGroup(x => x.Info, info =>
        {
            info.Field(x => x.Code);
            info.Collection(x => x.Notes, notes => notes.Item<ChangedNote>(note => note.Field(x => x.Text)));
        });
        root.Collection(x => x.Parts, parts => parts.Item<ChangedPart>(Part));
        return root.Build();
    }
}

public partial class ChangedRoot : KVRootNode
{
    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Info")]
    public ChangedRootInfo Info { get; } = new();

    [KVBind("Parts")]
    public KVCollectionNode<ChangedPart> Parts { get; } = new();
}

public partial class ChangedRootInfo : KVFieldGroupNode
{
    [KVBind("Code")]
    public partial string? Code { get; set; }

    [KVBind("Notes")]
    public KVCollectionNode<ChangedNote> Notes { get; } = new();
}

public partial class ChangedNote : KVCollectionItemNode
{
    [KVBind("Text")]
    public partial string? Text { get; set; }
}

public partial class ChangedInfo : KVFieldGroupNode
{
    [KVBind("Code")]
    public partial string? Code { get; set; }
}

public partial class ChangedPart : KVCollectionItemNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }

    [KVBind("Info")]
    public ChangedInfo Info { get; } = new();

    [KVBind("Detail")]
    public partial ChangedDetail? Detail { get; private set; }
}

public abstract class ChangedDetail : KVNestedNode;

public partial class ChangedAssembly : ChangedDetail
{
    [KVBind("Parts")]
    public KVCollectionNode<ChangedPart> Parts { get; } = new();
}

public partial class ChangedLeaf : ChangedDetail
{
    [KVBind("Supplier")]
    public partial string? Supplier { get; set; }
}
