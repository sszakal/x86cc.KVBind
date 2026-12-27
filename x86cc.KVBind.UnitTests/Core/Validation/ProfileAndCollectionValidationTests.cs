using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;

namespace x86cc.KVBind.UnitTests.Core;

public enum ValidationMode
{
    Quick,
    Full
}

public class ProfileAndCollectionValidationTests : KVModelTestBase
{
    public ProfileAndCollectionValidationTests()
    {
        this.RegisterModelDefinition<ProfileValidationModel>(builder =>
        {
            builder.Field(x => x.Status);
            builder.Field(x => x.Name, options =>
            {
                options.Validation(profiles => profiles
                    .For<FullValidationProfile>(rules => rules.Required().MaxLength(5)));
            });
        });

        this.RegisterModelDefinition<CollectionAdvancedValidationModel>(builder =>
        {
            builder.Field(x => x.Mode);
            builder.Collection(x => x.Items, options =>
            {
                options.Item<CollectionAdvancedValidationItem>(item => item.Field(x => x.Amount));
                options.MaxCount(2);
                options.Validation(profiles => profiles.For<FullValidationProfile>(rules =>
                    rules.MinCount(1).AggregateSum<CollectionAdvancedValidationItem, decimal>(x => x.Amount).LessThanOrEqual(100m)));
            });
        });

        this.RegisterModelDefinition<CollectionBadAggregateValidationModel>(builder =>
        {
            builder.Field(x => x.Mode);
            builder.Collection(x => x.Items, options =>
            {
                options.Item<CollectionBadAggregateValidationItem>(item => item.Field(x => x.AmountText));
                options.Validation(profiles => profiles.For<FullValidationProfile>(rules =>
                    rules.AggregateSum("AmountText").LessThan(100m)));
            });
        });
    }

    [Fact]
    public void ProfileValidation_WhenProfileMatches_EvaluatesFieldProfileRules()
    {
        var model = this.CreateRoot<ProfileValidationModel>();
        model.Status = ValidationMode.Full;
        model.Name = "toolong";

        model.CommitSetup();
        var validation = model.Validate();

        InlineSnapshot.Validate(KVText.Of(validation.Errors), "Name: max_length: 'Name' must be at most 5 characters.");
    }

    [Fact]
    public void ProfileValidation_WhenProfileDoesNotMatch_SkipsFieldProfileRules()
    {
        var model = this.CreateRoot<ProfileValidationModel>();
        model.Status = ValidationMode.Quick;
        model.Name = string.Empty;

        model.CommitSetup();
        var validation = model.Validate();

        InlineSnapshot.Validate(KVText.Of(validation.Errors), "(nothing)");
    }

    [Fact]
    public void CollectionValidation_WhenCollectionRulesRun_ReturnsMaxCountError()
    {
        var model = this.CreateRoot<CollectionAdvancedValidationModel>();
        model.Mode = ValidationMode.Full;

        var a = model.Items.Create();
        a.Amount = 60m;
        var b = model.Items.Create();
        b.Amount = 50m;
        _ = model.Items.Create();

        model.CommitSetup();
        var validation = model.Validate();

        InlineSnapshot.Validate(KVText.Of(validation.Errors), """
            Items: max_count: 'Items' collection must contain at most 2 item(s).
            Items: aggregate_less_than_or_equal: 'Items' aggregate sum for 'Amount' is invalid.
            """);
    }

    [Fact]
    public void CollectionValidation_WhenAggregateFieldIsNotNumeric_ReportsNonNumericValue()
    {
        var model = this.CreateRoot<CollectionBadAggregateValidationModel>();
        model.Mode = ValidationMode.Full;
        var item = model.Items.Create();
        item.AmountText = "abc";
        var itemId = model.Items.GetItemId(item);

        model.CommitSetup();
        var errors = model.Validate().Errors;

        errors.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Path = $"Items/{itemId}/AmountText", Code = "aggregate_non_numeric" });
    }

    [Fact]
    public void PatchValidation_WhenCollectionItemFieldChanges_ReturnsCollectionAggregateError()
    {
        var model = this.CreateRoot<CollectionAdvancedValidationModel>();
        model.Mode = ValidationMode.Full;
        var item = model.Items.Create();
        item.Amount = 110m;
        var itemId = model.Items.GetItemId(item);

        model.CommitSetup();
        var batch = model.Patch(KVPatchOperation.Set($"/Items/{itemId}/Amount", 120m));

        var validation = batch.Validate();
        InlineSnapshot.Validate(KVText.Of(validation.Errors), "Items: aggregate_less_than_or_equal: 'Items' aggregate sum for 'Amount' is invalid.");
    }
}

public partial class ProfileValidationModel : KVRootNode
{
    [KVBind("Status")]
    public partial ValidationMode Status { get; set; }

    [KVBind("Name")]
    public partial string Name { get; set; }

    protected override KVValidationProfile GetValidationProfile()
    {
        return this.Status == ValidationMode.Full ? FullValidationProfile.Instance : QuickValidationProfile.Instance;
    }
}

public partial class CollectionAdvancedValidationModel : KVRootNode
{
    [KVBind("Mode")]
    public partial ValidationMode Mode { get; set; }

    [KVBind("Items")]
    public KVCollectionNode<CollectionAdvancedValidationItem> Items { get; } = new();

    protected override KVValidationProfile GetValidationProfile()
    {
        return this.Mode == ValidationMode.Full ? FullValidationProfile.Instance : QuickValidationProfile.Instance;
    }
}

public partial class CollectionAdvancedValidationItem : KVCollectionItemNode
{
    [KVBind("Amount")]
    public partial decimal Amount { get; set; }
}

public partial class CollectionBadAggregateValidationModel : KVRootNode
{
    [KVBind("Mode")]
    public partial ValidationMode Mode { get; set; }

    [KVBind("Items")]
    public KVCollectionNode<CollectionBadAggregateValidationItem> Items { get; } = new();

    protected override KVValidationProfile GetValidationProfile()
    {
        return this.Mode == ValidationMode.Full ? FullValidationProfile.Instance : QuickValidationProfile.Instance;
    }
}

public partial class CollectionBadAggregateValidationItem : KVCollectionItemNode
{
    [KVBind("AmountText")]
    public partial string AmountText { get; set; }
}

public sealed record QuickValidationProfile : KVValidationProfile
{
    private QuickValidationProfile()
    {
    }

    public static QuickValidationProfile Instance { get; } = new();
}

public sealed record FullValidationProfile : KVValidationProfile
{
    private FullValidationProfile()
    {
    }

    public static FullValidationProfile Instance { get; } = new();
}
