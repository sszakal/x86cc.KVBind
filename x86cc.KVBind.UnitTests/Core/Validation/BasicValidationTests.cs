using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

public class BasicValidationTests : KVModelTestBase
{
    public BasicValidationTests()
    {
        this.RegisterModelDefinition<ValidationRootNode>(builder =>
        {
            builder.Field(x => x.Title, options => options.Required());
            builder.Collection(x => x.Items, options =>
            {
                options.NotEmpty();
                options.Item<ValidationItemNode>(item => item.Field(x => x.Amount));
            });
        });
    }

    [Fact]
    public void Validation_WhenRequiredFieldsAndCollectionsAreEmpty_ReturnsErrors()
    {
        var model = new KVModelRoot();
        var root = this.CreateRoot<ValidationRootNode>(model);

        var result = root.Validate();

        InlineSnapshot.Validate(KVText.Of(result.Errors), """
            Title: required: 'Title' is required.
            Items: not_empty: 'Items' collection cannot be empty.
            Items: min_count: 'Items' collection must contain at least 1 item(s).
            """);
    }

    [Fact]
    public void Validation_WhenCollectionMeetsRequirements_ReturnsNoNotEmptyError()
    {
        var model = new KVModelRoot();
        var root = this.CreateRoot<ValidationRootNode>(model);

        root.Title = "Valid";
        var item = root.Items.Create();
        item.Amount = 10;

        var result = root.Validate();

        InlineSnapshot.Validate(KVText.Of(result.Errors), "(nothing)");
    }

    private sealed class ValidationRootNode : KVRootNode
    {
        public ValidationCollectionNode Items { get; } = new();

        public string? Title
        {
            get => this.GetField<string?>("Title");
            set => this.SetField("Title", value);
        }
    }

    private sealed class ValidationCollectionNode : KVCollectionNode<ValidationItemNode>;

    private sealed class ValidationItemNode : KVCollectionItemNode
    {
        public int Amount
        {
            get => this.GetField<int>("Amount");
            set => this.SetField("Amount", value);
        }
    }
}
