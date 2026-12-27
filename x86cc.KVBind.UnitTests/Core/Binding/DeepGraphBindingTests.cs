using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

public class DeepGraphBindingTests : DeepGraphTestBase
{
    [Fact]
    public void DeepGraphBinding_WhenLeafNestedNodeIsEdited_StoresExpectedCanonicalPaths()
    {
        var model = new KVModelRoot();
        var root = this.CreateRoot<DeepNestedCollectionRoot>(model);
        var leafPath = CreateDeepLeaf(root, out var leaf);

        leaf.LeafField = "leaf-1";
        root.Patch(KVPatchOperation.Init($"/{leafPath}/Animal", "DOG"));
        root.Patch(KVPatchOperation.Set($"/{leafPath}/Animal/DogName", "Rex"));

        InlineSnapshot.Validate(KVText.Of(model.Overlay.Changes), """
            Level1Collection/$items: ["11111111-1111-1111-1111-111111111111"]
            Level1Collection/11111111-1111-1111-1111-111111111111/$type: "DeepLevel1Item"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/$items: ["22222222-2222-2222-2222-222222222222"]
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/$type: "DeepLevel2Item"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/$items: ["33333333-3333-3333-3333-333333333333"]
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/$type: "DeepLevel3Item"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/$items: ["44444444-4444-4444-4444-444444444444"]
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/44444444-4444-4444-4444-444444444444/$type: "DeepLevel4Item"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/44444444-4444-4444-4444-444444444444/Animal/$type: "DOG"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/44444444-4444-4444-4444-444444444444/Animal/DogName: "Rex"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/44444444-4444-4444-4444-444444444444/LeafField: "leaf-1"
            """);

        var dog = leaf.Animal.Should().BeOfType<DeepDogNode>().Subject;
        dog.DogName.Should().Be("Rex");
    }

    [Fact]
    public void DeepGraphBinding_WhenCommittedAndRebound_HydratesLeafNestedNode()
    {
        var model = new KVModelRoot();
        var root = this.CreateRoot<DeepNestedCollectionRoot>(model);
        var leafPath = CreateDeepLeaf(root, out var leaf);

        leaf.LeafField = "leaf-1";
        root.Patch(KVPatchOperation.Init($"/{leafPath}/Animal", "DOG"));
        root.Patch(KVPatchOperation.Set($"/{leafPath}/Animal/DogName", "Rex"));
        this.CommitAndContinue(root, model, new List<KVCommit>());

        var hydratedLeaf = GetDeepLeaf(root);
        hydratedLeaf.LeafField.Should().Be("leaf-1");
        var dog = hydratedLeaf.Animal.Should().BeOfType<DeepDogNode>().Subject;
        dog.DogName.Should().Be("Rex");
    }
}
