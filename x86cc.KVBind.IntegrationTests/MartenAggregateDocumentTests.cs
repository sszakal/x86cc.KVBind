using AwesomeAssertions;
using JasperFx;
using Marten;
using Weasel.Core;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;
using x86cc.KVBind.Core.Serialization;
using x86cc.KVBind.IntegrationTests.Fixtures;

namespace x86cc.KVBind.IntegrationTests;

// An application's own document with a KVBind state in it, stored in PostgreSQL: saved, searched, drafted and committed.
public sealed class MartenAggregateDocumentTests : PostgresMartenTestBase
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AnOrder_IsSavedFoundDraftedAndCommitted()
    {
        var bob = await this.SaveOrderAsync("Pumps", "Bob");
        await this.SaveOrderAsync("Valves", "Carl");

        // Found by a copy of a [KVBind] field; what comes back is bound and ready to use.
        Guid draftId;
        await using (var session = this.Store.LightweightSession())
        {
            var order = await session.Query<SalesOrder>().Where(x => x.State.CustomerName == "Bob").SingleAsync();
            order.Id.Should().Be(bob);
            order.State.Title.Should().Be("Pumps");

            var draft = new SalesOrderDraft { Id = Guid.NewGuid(), OrderId = order.Id, User = "ann", State = order.State.OpenDraft("ann") };
            draft.State.Customer.Name = "Dora";
            draft.State.Lines.Create("b").Amount = 20;
            session.Store(draft);
            await session.SaveChangesAsync();
            draftId = draft.Id;
        }

        // Days later: the draft is found by what the user typed, the order still by what is committed.
        await using (var session = this.Store.LightweightSession())
        {
            (await session.Query<SalesOrder>().CountAsync(x => x.State.CustomerName == "Dora")).Should().Be(0);
            var draft = await session.Query<SalesOrderDraft>().Where(x => x.User == "ann" && x.State.CustomerName == "Dora").SingleAsync();
            draft.State.Title = "More pumps";
            session.Store(draft);
            await session.SaveChangesAsync();
        }

        await using (var session = this.Store.LightweightSession())
        {
            var draft = (await session.LoadAsync<SalesOrderDraft>(draftId))!;
            var order = (await session.LoadAsync<SalesOrder>(draft.OrderId))!;
            var commit = draft.State.CreateCommit(Now);
            order.State.Apply(commit);
            session.Store(order);
            session.Store(new SalesOrderCommit { Id = commit.CommitId, OrderId = order.Id, Commit = commit });
            session.Delete(draft);
            await session.SaveChangesAsync();
        }

        await using (var session = this.Store.QuerySession())
        {
            var order = await session.Query<SalesOrder>().Where(x => x.State.CustomerName == "Dora" && x.State.Total > 30).SingleAsync();
            order.State.Title.Should().Be("More pumps");
            order.IsLocked.Should().BeFalse();
            (await session.Query<SalesOrderDraft>().CountAsync()).Should().Be(0);

            // The commits rebuild the state; what is not [KVBind] only the document has.
            var rebuilt = SalesOrderState.Schema.NewSnapshot();
            var commits = (await session.Query<SalesOrderCommit>().Where(x => x.OrderId == order.Id).ToListAsync()).Select(x => x.Commit).ToList();
            rebuilt.Apply(commits.OrderBy(commit => commit.PreviousCommitId is not null));
            rebuilt.Data.Should().BeEquivalentTo(order.State.GetOverlay().Snapshot.Data);
        }
    }

    [Fact]
    public async Task ACopy_CanBeIndexed()
    {
        await this.SaveOrderAsync("Pumps", "Bob");

        await using var session = this.Store.QuerySession();
        var indexes = await session.QueryAsync<string>("select indexdef from pg_indexes where tablename = 'mt_doc_salesorder' and indexdef like '%customerName%'");

        indexes.Should().ContainSingle().Which.Should().Contain("'state'");
    }

    // A lock is no data of the order, but it is in the same document: the one who saves second has to look again.
    [Fact]
    public async Task ALockAndACommitAtTheSameMoment_DoNotOverwriteEachOther()
    {
        var id = await this.SaveOrderAsync("Pumps", "Bob");
        await using var locking = this.Store.LightweightSession();
        await using var committing = this.Store.LightweightSession();
        var toLock = (await locking.LoadAsync<SalesOrder>(id))!;
        var toCommit = (await committing.LoadAsync<SalesOrder>(id))!;

        toLock.IsLocked = true;
        locking.Store(toLock);
        await locking.SaveChangesAsync();
        toCommit.State.Title = "Valves";
        toCommit.State.Commit(Now);
        committing.Store(toCommit);

        await ((Func<Task>)(() => committing.SaveChangesAsync())).Should().ThrowAsync<ConcurrencyException>();
        await using var session = this.Store.QuerySession();
        var order = (await session.LoadAsync<SalesOrder>(id))!;
        order.IsLocked.Should().BeTrue();
        order.State.Title.Should().Be("Pumps");
    }

    // The search copy of an inherited value is as old as the child's document.
    [Fact]
    public async Task AChild_IsLoadedWithItsParent_AndSearchedByWhatItWasSavedWith()
    {
        var parentId = await this.SaveOrderAsync("Frame contract", "Bob");
        var childId = Guid.NewGuid();
        await using (var session = this.Store.LightweightSession())
        {
            var parent = (await session.LoadAsync<SalesOrder>(parentId))!;
            var child = new SalesOrder { Id = childId, ParentId = parentId, State = parent.State.CreateChild<SalesOrderState>() };
            child.State.Title = "Call-off";
            child.State.Commit(Now);
            session.Store(child);
            await session.SaveChangesAsync();
        }

        await using (var session = this.Store.LightweightSession())
        {
            var parent = (await session.LoadAsync<SalesOrder>(parentId))!;
            parent.State.Customer.Name = "Carl";
            parent.State.Commit(Now);
            session.Store(parent);
            await session.SaveChangesAsync();
        }

        await using (var session = this.Store.LightweightSession())
        {
            var child = await session.Query<SalesOrder>().Where(x => x.ParentId == parentId && x.State.CustomerName == "Bob").SingleAsync();
            child.State.GetStatus().Should().Be(KVStateStatus.NeedsParent);
            child.State.Bind((await session.LoadAsync<SalesOrder>(parentId))!.State);
            child.State.Title.Should().Be("Call-off");
            child.State.CustomerName.Should().Be("Carl");

            session.Store(child);
            await session.SaveChangesAsync();
            (await session.Query<SalesOrder>().CountAsync(x => x.State.CustomerName == "Carl")).Should().Be(2);
        }
    }

    protected override void Configure(StoreOptions options)
    {
        options.UseSystemTextJsonForSerialization(EnumStorage.AsString, Casing.CamelCase, json => json.AddKVState<SalesOrderState>(SalesOrderState.Schema));
        options.Schema.For<SalesOrder>().UseOptimisticConcurrency(true).Index(x => x.State.CustomerName!);
    }

    private async Task<Guid> SaveOrderAsync(string title, string customer)
    {
        var state = KVRootNode.CreateNew<SalesOrderState>(KVOverlay.Create(SalesOrderState.Schema.NewSnapshot(), "setup"), SalesOrderState.Schema);
        state.Title = title;
        state.Customer.Name = customer;
        state.Lines.Create("a").Amount = 12.5m;
        var order = new SalesOrder { Id = Guid.NewGuid(), State = state };
        var commit = state.Commit(Now);

        await using var session = this.Store.LightweightSession();
        session.Store(order);
        session.Store(new SalesOrderCommit { Id = commit.CommitId, OrderId = order.Id, Commit = commit });
        await session.SaveChangesAsync();
        return order.Id;
    }
}

public sealed class SalesOrder : IKVDocument<Guid, SalesOrderState>
{
    public Guid Id { get; set; }

    public Guid? ParentId { get; set; }

    public bool IsLocked { get; set; }

    public SalesOrderState State { get; set; } = null!;
}

public sealed class SalesOrderDraft
{
    public Guid Id { get; set; }

    public Guid OrderId { get; set; }

    public string User { get; set; } = string.Empty;

    public SalesOrderState State { get; set; } = null!;
}

public sealed class SalesOrderCommit
{
    public Guid Id { get; set; }

    public Guid OrderId { get; set; }

    public KVCommit Commit { get; set; } = null!;
}

public partial class SalesOrderState : KVRootNode
{
    public static KVNodeDefinition Schema { get; } = Build();

    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Customer")]
    public SalesCustomer Customer { get; } = new();

    [KVBind("Lines")]
    public KVCollectionNode<SalesLine> Lines { get; } = new();

    public string? CustomerName => this.Customer.Name;

    public decimal Total => this.Lines.Sum(line => line.Amount ?? 0);

    private static KVNodeDefinition Build()
    {
        var order = new KVBindBuilder<SalesOrderState>();
        order.Field(x => x.Title);
        order.FieldGroup(x => x.Customer, customer => customer.Field(x => x.Name), customer => customer.Inherited());
        order.Collection(x => x.Lines, lines => lines.Item<SalesLine>("LINE", line => line.Field(x => x.Amount)));
        return order.Build();
    }
}

public partial class SalesCustomer : KVFieldGroupNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }
}

public partial class SalesLine : KVCollectionItemNode
{
    [KVBind("Amount")]
    public partial decimal? Amount { get; set; }
}
