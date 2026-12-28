using System.Text.Json;
using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Validation;

public interface IAwCover
{
    string Code { get; }
}

// Allowed values that are objects of different classes behind a base type or an interface. Only their token is
// stored; the field returns the declared object.
public class AllowedObjectTests
{
    private static readonly IAwCover[] Covers = [new AwFire(), new AwFlood()];

    private static readonly KVNodeDefinition Definition = BuildDefinition();

    [Fact]
    public void Fields_StoreTheTokens_AndReturnTheDeclaredObjects()
    {
        var root = Open();
        root.Plan = AwPlan.Gold;
        root.Plans = [AwPlan.Gold, AwPlan.Basic];
        root.Cover = Covers[1];
        root.Covers = [Covers[0], Covers[1]];

        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Cover: "flood"
            Covers: ["fire","flood"] (List`1)
            Plan: "gold"
            Plans: ["gold","basic"] (List`1)
            """);

        var stored = JsonSerializer.Deserialize<KVDictionary>(JsonSerializer.Serialize(root.Model.Overlay.Changes))!;
        var loaded = Open(stored);
        loaded.Plan.Should().BeSameAs(AwPlan.Gold);
        loaded.Plan.Fee(100).Should().Be(50);
        loaded.Plans.Should().Equal(AwPlan.Gold, AwPlan.Basic);
        loaded.Cover.Should().BeSameAs(Covers[1]);
        loaded.Covers.Should().Equal(Covers);
        loaded.Validate().Errors.Should().BeEmpty();
    }

    [Fact]
    public void AnotherObjectWithADeclaredToken_StandsForTheDeclaredOne()
    {
        var root = Open();

        root.Plan = new AwGoldPlan();
        root.Plans = [new AwBasicPlan(), AwPlan.Gold];
        root.Cover = new AwFire();
        root.Covers = [new AwFlood()];

        root.Plan.Should().BeSameAs(AwPlan.Gold);
        root.Plans.Should().Equal(AwPlan.Basic, AwPlan.Gold);
        root.Cover.Should().BeSameAs(Covers[0]);
        root.Covers.Should().Equal(Covers[1]);
    }

    [Fact]
    public void AssigningAnotherObjectWithTheSameToken_IsNoEdit()
    {
        var root = Open();
        root.Plan = AwPlan.Gold;
        root.Plans = [AwPlan.Gold];
        var snapshot = new KVSnapshot();
        snapshot.Apply(root.CreateCommit(DateTimeOffset.UnixEpoch));
        root = KVRootNode.Create<AwRoot>(KVOverlay.Create(snapshot, "user"), Definition);

        root.Plan = new AwGoldPlan();
        root.Plans = [new AwGoldPlan()];

        root.Model.Overlay.HasChanges.Should().BeFalse();
    }

    [Fact]
    public void AnObjectWithAnUndeclaredToken_IsRejected_AndChangesNothing()
    {
        var root = Open();
        root.Plan = AwPlan.Basic;
        var before = KVText.Of(root.Model.Overlay.Changes).ToString();

        root.Invoking(x => x.Plan = new AwSecretPlan()).Should().Throw<InvalidOperationException>()
            .WithMessage("'secret plan' is not an allowed value of field 'Plan'. Value is not part of allowed values.");
        root.Invoking(x => x.Plans = [AwPlan.Gold, new AwSecretPlan()]).Should().Throw<InvalidOperationException>()
            .WithMessage("The list holds what is not an allowed value of field 'Plans'. *");

        KVText.Of(root.Model.Overlay.Changes).ToString().Should().Be(before);
    }

    [Fact]
    public void Patches_SetTheObjectByItsToken()
    {
        var root = Open();

        root.Patch(
            KVPatchOperation.Set("/Plan", "basic"),
            KVPatchOperation.Set("/Cover", "fire"),
            KVPatchOperation.Set("/Plans", new[] { "gold" }));

        root.Plan.Should().BeSameAs(AwPlan.Basic);
        root.Cover.Should().BeSameAs(Covers[0]);
        root.Plans.Should().Equal(AwPlan.Gold);

        root.Patch(KVPatchOperation.Set("/Plan", "secret"));
        InlineSnapshot.Validate(KVText.Of(root.Validate().Errors), """
            Plan: allowed_values: Value for field 'Plan' is not part of configured allowed values.
            """);
    }

    // The selector is only asked about declared texts and numbers: here it fails for any other.
    [Fact]
    public void AnUndeclaredSimpleValue_IsNotPassedToTheSelector()
    {
        var codes = new Dictionary<string, string>(StringComparer.Ordinal) { ["red"] = "r", ["blue"] = "b" };
        var builder = new KVBindBuilder<AwRoot>();
        builder.Field(x => x.Color, field => field.AllowedValues(codes.Keys, value => codes[value!]));
        var root = KVRootNode.Create<AwRoot>(KVOverlay.Create(new KVSnapshot(), "user"), builder.Build());

        root.Color = "green";

        InlineSnapshot.Validate(KVText.Of(root.Validate().Errors), """
            Color: allowed_values: Value for field 'Color' is not part of configured allowed values.
            """);
    }

    private static AwRoot Open(KVDictionary? changes = null)
    {
        var overlay = KVOverlay.Create(new KVSnapshot(), "user");
        if (changes is not null) overlay.Changes = changes;
        return KVRootNode.Create<AwRoot>(overlay, Definition);
    }

    private static KVNodeDefinition BuildDefinition()
    {
        var builder = new KVBindBuilder<AwRoot>();
        builder.Field(x => x.Plan, field => field.AllowedValues(AwPlan.All, plan => plan!.Id));
        builder.Field(x => x.Plans, field => field.AllowedElementValues(AwPlan.All, plan => plan.Id));
        builder.Field(x => x.Cover, field => field.AllowedValues(Covers, cover => cover!.Code));
        builder.Field(x => x.Covers, field => field.AllowedElementValues(Covers, cover => cover.Code));
        return builder.Build();
    }
}

public abstract class AwPlan
{
    public static readonly AwPlan Basic = new AwBasicPlan();

    public static readonly AwPlan Gold = new AwGoldPlan();

    public static IReadOnlyList<AwPlan> All => [Basic, Gold];

    public abstract string Id { get; }

    public abstract decimal Fee(decimal amount);

    public override string ToString() => $"{this.Id} plan";
}

public sealed class AwBasicPlan : AwPlan
{
    public override string Id => "basic";

    public override decimal Fee(decimal amount) => amount;
}

public sealed class AwGoldPlan : AwPlan
{
    public override string Id => "gold";

    public override decimal Fee(decimal amount) => amount / 2;
}

public sealed class AwSecretPlan : AwPlan
{
    public override string Id => "secret";

    public override decimal Fee(decimal amount) => 0;
}

public sealed class AwFire : IAwCover
{
    public string Code => "fire";
}

public sealed class AwFlood : IAwCover
{
    public string Code => "flood";
}

public partial class AwRoot : KVRootNode
{
    [KVBind("Plan")]
    public partial AwPlan? Plan { get; set; }

    [KVBind("Plans")]
    public partial List<AwPlan>? Plans { get; set; }

    [KVBind("Cover")]
    public partial IAwCover? Cover { get; set; }

    [KVBind("Covers")]
    public partial IAwCover[]? Covers { get; set; }

    [KVBind("Color")]
    public partial string? Color { get; set; }
}
