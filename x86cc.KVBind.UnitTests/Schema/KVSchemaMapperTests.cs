using System.Text.Json;
using System.Xml.Serialization;
using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Schema;

namespace x86cc.KVBind.UnitTests.Schema;

public enum SchemaLevel
{
    Low = 1,
    Medium = 2,
    High = 3,
}

public class KVSchemaMapperTests
{
    private static readonly KVSchemaDocument Schema = KVSchemaMapper.Map(BuildDefinition(), nameof(SchemaPolicy));

    [Fact]
    public void Document_CarriesModelNameLastMigrationAndUnkeyedRoot()
    {
        Schema.Model.Should().Be("SchemaPolicy");
        Schema.LastMigration.Should().Be("v2");
        Schema.Root.Key.Should().BeEmpty();
        Schema.Root.Operations.Should().Equal("SUBMIT");
    }

    [Theory]
    [InlineData("Title", KVSchemaValueKind.String, false, true)]
    [InlineData("Count", KVSchemaValueKind.Integer, false, false)]
    [InlineData("Amount", KVSchemaValueKind.Decimal, false, true)]
    [InlineData("Ratio", KVSchemaValueKind.Number, false, false)]
    [InlineData("Active", KVSchemaValueKind.Boolean, false, false)]
    [InlineData("Starts", KVSchemaValueKind.Date, false, true)]
    [InlineData("Stamp", KVSchemaValueKind.DateTime, false, false)]
    [InlineData("Level", KVSchemaValueKind.Enum, false, false)]
    [InlineData("Tags", KVSchemaValueKind.String, true, true)]
    public void Fields_MapValueKindArrayAndNullability(string key, KVSchemaValueKind kind, bool isArray, bool isNullable)
    {
        var field = Field(Schema.Root, key);

        field.Kind.Should().Be(kind);
        field.IsArray.Should().Be(isArray);
        field.IsNullable.Should().Be(isNullable);
    }

    // Defaults and bounds are invariant text. Allowed values keep the order they were declared in. Annotations are
    // sorted, and those that are objects are left out.
    [Fact]
    public void Fields_CarryLabelsConstraintsDefaultsAllowedValuesAndAnnotations()
    {
        InlineSnapshot.Validate(Show(Schema.Root.Fields), """
            - Key: Title
              Label: Policy title
              Kind: String
              IsNullable: true
              IsRequired: true
              MinLength: 3
              MaxLength: 80
              Pattern: [A-Z].*
              Annotations:
                - Key: ui:control
                  Value: text
                  Kind: String
                - Key: ui:order
                  Value: 1
                  Kind: Integer
            - Key: Count
              Kind: Integer
              HasDefault: true
              DefaultValue: 3
            - Key: Amount
              Kind: Decimal
              IsNullable: true
              IsReadOnly: true
              Min: 0
              Max: 1000.5
            - Key: Ratio
              Kind: Number
            - Key: Active
              Kind: Boolean
            - Key: Starts
              Kind: Date
              IsNullable: true
              Min: 2020-01-01
            - Key: Stamp
              Kind: DateTime
            - Key: Level
              Kind: Enum
              EnumMembers:
                - Low
                - Medium
                - High
              HasDefault: true
              DefaultValue: Medium
              AllowedValues:
                Options:
                  - Id: 1
                    Label: Low
                  - Id: 2
                    Label: Medium
                  - Id: 3
                    Label: High
            - Key: Coverage
              Kind: String
              IsNullable: true
              AllowedValues:
                Options:
                  - Id: basic
                    Label: Basic
                  - Id: collision
                    Label: Collision
                    Template: Collision — {Deductible:C}
                    Placeholders:
                      - Name: Deductible
                        Label: Deductible amount
                        Kind: Decimal
                        IsRequired: true
            - Key: Tags
              Kind: String
              IsArray: true
              IsNullable: true
              AllowedValues:
                AppliesToElements: true
                Options:
                  - Id: urgent
                    Label: Urgent
                  - Id: vip
                    Label: VIP
            """);
    }

    [Fact]
    public void Group_IsNestedWithItsFlags()
    {
        InlineSnapshot.Validate(Show(Schema.Root.Groups), """
            - Key: Holder
              Label: Policy holder
              IsResettable: true
              Fields:
                - Key: Name
                  Kind: String
                  IsNullable: true
              Annotations:
                - Key: ui:role
                  Value: section
                  Kind: String
            """);
    }

    [Fact]
    public void Collection_CarriesItemTypesRulesSeedsAndOperations()
    {
        InlineSnapshot.Validate(Show(Schema.Root.Collections), """
            - Key: Items
              Label: Covered items
              MinCount: 1
              MaxCount: 10
              AllowedOperations:
                - ADD
                - REMOVE
                - RENUMBER
              Operations:
                - RENUMBER
              ItemTypes:
                - Token: ITEM
                  Node:
                    Key:
                    Fields:
                      - Key: Value
                        Kind: Decimal
                - Token: VEHICLE
                  Node:
                    Key:
                    Fields:
                      - Key: Value
                        Kind: Decimal
                      - Key: Plate
                        Kind: String
                        IsNullable: true
                    Operations:
                      - INSPECT
              Seeds:
                - ItemId: base
                  TypeToken: ITEM
              AggregateRules:
                - FieldKey: Value
                  Comparison: LessThanOrEqual
                  Threshold: 5000
                  ErrorCode: aggregate_less_than_or_equal
            """);
    }

    [Fact]
    public void Collection_WithoutRestriction_AllowsEveryOperation()
    {
        var items = Schema.Root.Collections[0].ItemTypes[0].Node;

        items.Collections.Should().BeEmpty();
        KVSchemaMapper.Map(BuildDefinition(restrictItems: false), "x").Root.Collections[0].AllowedOperations.Should().BeNull();
    }

    [Fact]
    public void NestedNode_CarriesTypesDefaultAndRequired()
    {
        InlineSnapshot.Validate(Show(Schema.Root.NestedNodes), """
            - Key: Payer
              IsRequired: true
              DefaultType: PERSON
              Types:
                - Token: PERSON
                  Node:
                    Key:
                    Fields:
                      - Key: FullName
                        Kind: String
                        IsNullable: true
                - Token: COMPANY
                  Node:
                    Key:
                    Fields:
                      - Key: CompanyName
                        Kind: String
                        IsNullable: true
            """);
    }

    [Fact]
    public void Mapping_IsDeterministic()
    {
        var again = KVSchemaMapper.Map(BuildDefinition(), nameof(SchemaPolicy));

        JsonSerializer.Serialize(again).Should().Be(JsonSerializer.Serialize(Schema));
    }

    [Fact]
    public void Document_RoundTripsThroughJsonWithDefaultOptions()
    {
        var json = JsonSerializer.Serialize(Schema);

        var back = JsonSerializer.Deserialize<KVSchemaDocument>(json);

        JsonSerializer.Serialize(back).Should().Be(json);
    }

    [Fact]
    public void Document_RoundTripsThroughXml()
    {
        var serializer = new XmlSerializer(typeof(KVSchemaDocument));
        using var writer = new StringWriter();
        serializer.Serialize(writer, Schema);

        using var reader = new StringReader(writer.ToString());
        var back = (KVSchemaDocument)serializer.Deserialize(reader)!;

        JsonSerializer.Serialize(back).Should().Be(JsonSerializer.Serialize(Schema));
    }

    // Without the empty lists. An empty AllowedOperations is shown: it allows nothing, while an absent one allows all.
    private static SnapshotText Show(object part) => new(string.Join('\n', InlineSnapshotSettings.Default.SnapshotSerializer.Serialize(part)!
        .Split('\n')
        .Where(line => !line.EndsWith(": []", StringComparison.Ordinal) || line.Contains("AllowedOperations", StringComparison.Ordinal))));

    private static KVFieldSchema Field(KVNodeSchema node, string key) => node.Fields.Single(f => f.Key == key);

    private static KVNodeDefinition BuildDefinition(bool restrictItems = true)
    {
        var builder = new KVBindBuilder<SchemaPolicy>();
        builder.Field(x => x.Title, f => f
            .DisplayName("Policy title")
            .Required()
            .MinLength(3)
            .MaxLength(80)
            .Pattern("[A-Z].*")
            .Annotate("ui:order", 1)
            .Annotate("ui:control", "text")
            .Annotate("internal:callback", new object()));
        builder.Field(x => x.Count, f => f.Default(3));
        builder.Field(x => x.Amount, f => f.Range(0m, 1000.5m).PatchReadOnly());
        builder.Field(x => x.Ratio);
        builder.Field(x => x.Active);
        builder.Field(x => x.Starts, f => f.Min(new DateOnly(2020, 1, 1)));
        builder.Field(x => x.Stamp);
        builder.Field(x => x.Level, f => f
            .Default(SchemaLevel.Medium)
            .AllowedValues([SchemaLevel.Low, SchemaLevel.Medium, SchemaLevel.High], level => (int)level, level => level.ToString()));
        builder.Field(x => x.Coverage, f => f
            .AllowedValue("basic", "basic", "Basic")
            .AllowedValueComponent("collision", "collision", "Collision", c => c
                .Template("Collision — {Deductible:C}")
                .Placeholder<decimal>("Deductible", "Deductible amount")));
        builder.Field(x => x.Tags, f => f
            .AllowedElementValue("urgent", "urgent", "Urgent")
            .AllowedElementValue("vip", "vip", "VIP"));

        builder.FieldGroup(
            x => x.Holder,
            holder => holder.Field(x => x.Name),
            options => options.DisplayName("Policy holder").Resettable().Annotate("ui:role", "section"));

        builder.Collection(x => x.Items, items =>
        {
            items.DisplayName("Covered items");
            items.Item<SchemaItem>("ITEM", item => item.Field(x => x.Value));
            items.Item<SchemaVehicle>("VEHICLE", vehicle =>
            {
                vehicle.Field(x => x.Value);
                vehicle.Field(x => x.Plate);
                vehicle.Operation(x => x.Inspect);
            });
            items.Seed<SchemaItem>("base");
            items.MinCount(1).MaxCount(10);
            items.AggregateSum<SchemaItem, decimal>(x => x.Value).LessThanOrEqual(5000m);
            items.Operation<int>("RENUMBER", x => x.Renumber);
            if (restrictItems)
            {
                items.AllowOperations(KVPatchOperations.Remove, KVPatchOperations.Add, "RENUMBER");
            }
        });

        builder.NestedNode(x => x.Payer, payer => payer
            .Bind<SchemaPerson>("PERSON", p => p.Field(x => x.FullName))
            .Bind<SchemaCompany>("COMPANY", c => c.Field(x => x.CompanyName))
            .DefaultType<SchemaPerson>()
            .Required());

        builder.Operation(x => x.Submit);
        builder.Migration("v2", m => m.Backfill(KVTarget.Root.Seg("Count"), _ => 3));
        return builder.Build();
    }
}

public partial class SchemaPolicy : KVRootNode
{
    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Count")]
    public partial int Count { get; set; }

    [KVBind("Amount")]
    public partial decimal? Amount { get; set; }

    [KVBind("Ratio")]
    public partial double Ratio { get; set; }

    [KVBind("Active")]
    public partial bool Active { get; set; }

    [KVBind("Starts")]
    public partial DateOnly? Starts { get; set; }

    [KVBind("Stamp")]
    public partial DateTimeOffset Stamp { get; set; }

    [KVBind("Level")]
    public partial SchemaLevel Level { get; set; }

    [KVBind("Coverage")]
    public partial string? Coverage { get; set; }

    [KVBind("Tags")]
    public partial string[]? Tags { get; set; }

    [KVBind("Holder")]
    public SchemaHolder Holder { get; } = new();

    [KVBind("Items")]
    public KVCollectionNode<SchemaItem> Items { get; } = new();

    [KVBind("Payer")]
    public partial SchemaPayer? Payer { get; private set; }

    public void Submit()
    {
        // Only declared: the tests need the operation's signature, not its effect.
    }

    public void Renumber(int start)
    {
        // Only declared: the tests need the operation's signature, not its effect.
    }
}

public partial class SchemaHolder : KVFieldGroupNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }
}

public partial class SchemaItem : KVCollectionItemNode
{
    [KVBind("Value")]
    public partial decimal Value { get; set; }
}

public partial class SchemaVehicle : SchemaItem
{
    [KVBind("Plate")]
    public partial string? Plate { get; set; }

    public void Inspect()
    {
        // Only declared: the tests need the operation's signature, not its effect.
    }
}

public abstract partial class SchemaPayer : KVNestedNode;

public partial class SchemaPerson : SchemaPayer
{
    [KVBind("FullName")]
    public partial string? FullName { get; set; }
}

public partial class SchemaCompany : SchemaPayer
{
    [KVBind("CompanyName")]
    public partial string? CompanyName { get; set; }
}
