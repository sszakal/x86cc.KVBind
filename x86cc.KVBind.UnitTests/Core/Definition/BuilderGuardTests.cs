using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// Definition mistakes that would mix up stored data if they went through, and a reaction loop.
public class BuilderGuardTests
{
    [Fact]
    public void ANestedSlot_RejectsTheSameTypeOrTokenTwice()
    {
        var sameType = () => Slot(slot => slot.Bind<GuardDog>("DOG", _ => { }).Bind<GuardDog>("HOUND", _ => { }));
        var sameToken = () => Slot(slot => slot.Bind<GuardDog>("DOG", _ => { }).Bind<GuardCat>("DOG", _ => { }));

        sameType.Should().Throw<InvalidOperationException>().WithMessage("*GuardDog*already declared*");
        sameToken.Should().Throw<InvalidOperationException>().WithMessage("*'DOG'*already declared*");
    }

    [Fact]
    public void ANestedSlot_CarriesItsDisplayNameAndAnnotations()
    {
        var slot = Slot(options => options.Bind<GuardDog>("DOG", _ => { }).DisplayName("Pet").Annotate("ui:control", "card"));

        slot.DisplayName.Should().Be("Pet");
        slot.Annotations["ui:control"].Should().Be("card");
    }

    [Fact]
    public void NodeTypes_CannotBeDeclaredAsFieldsOrGroups()
    {
        var builder = new KVBindBuilder<GuardRoot>();

        builder.Invoking(b => b.Field(x => x.Pet)).Should().Throw<InvalidOperationException>().WithMessage("*NestedNode*");
    }

    [Fact]
    public void AReactionThatKeepsTriggeringItself_IsStopped()
    {
        var builder = new KVBindBuilder<GuardRoot>();
        builder.Field(x => x.Count);
        builder.OnChange(path => path.Field(x => x.Count), x => x.CountUp);
        var root = KVRootNode.Create<GuardRoot>(KVOverlay.Create(new KVSnapshot(), "alice"), builder.Build());

        root.Invoking(r => r.Count = 1).Should().Throw<InvalidOperationException>().WithMessage("Cyclic change reaction*'Count'*");
    }

    private static KVNestedNodeDefinition Slot(Action<KVNestedNodeOptionsBuilder<GuardPet>> configure)
    {
        var builder = new KVBindBuilder<GuardRoot>();
        builder.NestedNode(x => x.Pet, configure);
        return builder.Build().NestedNodes.Single();
    }
}

public partial class GuardRoot : KVRootNode
{
    [KVBind("Count")]
    public partial int Count { get; set; }

    [KVBind("Pet")]
    public partial GuardPet? Pet { get; private set; }

    public void CountUp(KVChangeContext<GuardRoot> context) => this.Count++;
}

public abstract class GuardPet : KVNestedNode;

public class GuardDog : GuardPet;

public class GuardCat : GuardPet;
