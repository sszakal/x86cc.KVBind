using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

public class DeepGraphPatchTests : DeepGraphTestBase
{
    [Fact]
    public void DeepGraphPatch_WhenOperationsCreateDeepGraph_AppliesSequentiallyInOneRequest()
    {
        var model = new KVModelRoot();
        var root = this.CreateRoot<DeepNestedCollectionRoot>(model);

        var result = root.Patch(
            KVPatchOperation.Add("/Level1Collection", new KVAddPatchPayload(TestIds.Level1)),
            KVPatchOperation.Add($"/{Level1Path}/Level2Collection", new KVAddPatchPayload(TestIds.Level2)),
            KVPatchOperation.Add($"/{Level2Path}/Level3Collection", new KVAddPatchPayload(TestIds.Level3)),
            KVPatchOperation.Add($"/{Level3Path}/Level4Collection", new KVAddPatchPayload(TestIds.Level4)),
            KVPatchOperation.Set($"/{DeepLeafPath}/LeafField", "leaf-from-patch"),
            KVPatchOperation.Init($"/{DeepLeafPath}/Animal", "DOG"),
            KVPatchOperation.Set($"/{DeepLeafPath}/Animal/DogName", "Rex"));

        var leaf = GetDeepLeaf(root);
        leaf.LeafField.Should().Be("leaf-from-patch");
        leaf.Animal.Should().BeOfType<DeepDogNode>().Subject.DogName.Should().Be("Rex");
        InlineSnapshot.Validate(KVText.Of(result.Changes), "+ Level1Collection/11111111-1111-1111-1111-111111111111");
    }

    [Fact]
    public void DeepGraphPatch_WhenMiddleCollectionItemIsRemoved_RemovesDescendantSubtree()
    {
        var model = new KVModelRoot();
        var root = this.CreateRoot<DeepNestedCollectionRoot>(model);
        CreateDeepLeaf(root, out var leaf);
        leaf.LeafField = "base";
        root.Patch(KVPatchOperation.Init($"/{DeepLeafPath}/Animal", "DOG"));
        root.Patch(KVPatchOperation.Set($"/{DeepLeafPath}/Animal/DogName", "Rex"));
        this.CommitAndContinue(root, model, new List<KVCommit>());

        root.Patch(KVPatchOperation.Remove($"/{Level2Path}"));

        var level1 = root.Level1Collection.GetById(TestIds.Level1Text);
        level1.Should().NotBeNull();
        level1.Level2Collection.GetById(TestIds.Level2Text).Should().BeNull();
        InlineSnapshot.Validate(KVText.Of(root.GetAllChanges().Changes), "- Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222");
    }

    [Fact]
    public void DeepGraphPatch_WhenDeepPathIsDiscarded_RevertsLeafToSnapshot()
    {
        var model = new KVModelRoot();
        var root = this.CreateRoot<DeepNestedCollectionRoot>(model);
        CreateDeepLeaf(root, out var leaf);
        leaf.LeafField = "base";
        root.Patch(KVPatchOperation.Init($"/{DeepLeafPath}/Animal", "DOG"));
        root.Patch(KVPatchOperation.Set($"/{DeepLeafPath}/Animal/DogName", "Rex"));
        this.CommitAndContinue(root, model, new List<KVCommit>());

        leaf = GetDeepLeaf(root);
        leaf.LeafField = "draft";
        root.Patch(KVPatchOperation.Init($"/{DeepLeafPath}/Animal", "CAT"));
        root.Patch(KVPatchOperation.Set($"/{DeepLeafPath}/Animal/CatName", "Mittens"));

        root.Patch(KVPatchOperation.Discard($"/{DeepLeafPath}"));

        leaf = GetDeepLeaf(root);
        leaf.LeafField.Should().Be("base");
        leaf.Animal.Should().BeOfType<DeepDogNode>().Subject.DogName.Should().Be("Rex");
        root.GetAllChanges().Changes.Should().BeEmpty();
    }
}
