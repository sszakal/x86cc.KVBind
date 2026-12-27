using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

public class DeepGraphValidationTests : DeepGraphTestBase
{
    [Fact]
    public void DeepGraphValidation_WhenLeafNestedNodeRequiredFieldIsMissing_ReturnsCanonicalPath()
    {
        var model = new KVModelRoot();
        var root = this.CreateRoot<DeepNestedCollectionRoot>(model);
        var leafPath = CreateDeepLeaf(root, out var leaf);
        leaf.LeafField = "leaf";
        root.Patch(KVPatchOperation.Init($"/{leafPath}/Animal", "DOG"));

        var validation = root.Validate();

        InlineSnapshot.Validate(KVText.Of(validation.Errors), "Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/44444444-4444-4444-4444-444444444444/Animal/DogName: required: 'Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/44444444-4444-4444-4444-444444444444/Animal/DogName' is required.");
    }

    [Fact]
    public void DeepGraphValidation_WhenLeafNestedNodeRequiredFieldIsSet_ReturnsNoNestedNodeErrors()
    {
        var model = new KVModelRoot();
        var root = this.CreateRoot<DeepNestedCollectionRoot>(model);
        var leafPath = CreateDeepLeaf(root, out var leaf);
        leaf.LeafField = "leaf";
        root.Patch(KVPatchOperation.Init($"/{leafPath}/Animal", "DOG"));
        root.Patch(KVPatchOperation.Set($"/{leafPath}/Animal/DogName", "Rex"));

        var validation = root.Validate();

        InlineSnapshot.Validate(KVText.Of(validation.Errors), "(nothing)");
    }

    [Fact]
    public void DeepGraphValidation_WhenCommitHasDeepNestedValidationError_Throws()
    {
        var model = new KVModelRoot();
        var root = this.CreateRoot<DeepNestedCollectionRoot>(model);
        var leafPath = CreateDeepLeaf(root, out _);
        root.Patch(KVPatchOperation.Init($"/{leafPath}/Animal", "DOG"));

        var act = () => root.CreateCommit(DateTimeOffset.UtcNow);

        act.Should().Throw<KVChangeSetValidationException>()
            .Where(exception => exception.Errors.Any(error => error.Path == $"{leafPath}/Animal/DogName" && error.Code == "required"));
    }
}
