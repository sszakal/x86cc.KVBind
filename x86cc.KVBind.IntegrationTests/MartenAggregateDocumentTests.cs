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
            draft.State.TryAttachBase((await session.LoadAsync<SalesOrder>(draft.OrderId))!.State).Should().BeTrue();
            draft.State.Title = "More pumps";
            session.Store(draft);
            await session.SaveChangesAsync();
        }

        await using (var session = this.Store.LightweightSession())
        {
            var (draft, order) = await LoadDraftAsync(session, draftId);
            await CommitAsync(session, order, draft);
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

    [Fact]
    public async Task DraftsShareTheirBase_WhichTheCommitAfterTheLastOneCleansUp()
    {
        var id = await this.SaveOrderAsync("v1", "Bob");
        var (ann, ben, carl) = (await this.OpenDraftAsync(id, "ann"), await this.OpenDraftAsync(id, "ben"), await this.OpenDraftAsync(id, "carl"));
        (await this.BasesAsync(id)).Should().BeEmpty("they are all based on the order as it is");

        await this.CommitDraftAsync(ann, title: "v2");
        (await this.BasesAsync(id)).Should().Equal("v1");

        // Both read the same v1, and see nothing of v2.
        await using (var session = this.Store.LightweightSession())
        {
            foreach (var draftId in new[] { ben, carl })
                (await LoadDraftAsync(session, draftId)).Draft.State.Title.Should().Be("v1");
        }

        await this.RebaseAsync(ben);
        await this.CommitDraftAsync(ben, title: "v3");
        (await this.BasesAsync(id)).Should().BeEquivalentTo("v1", "v2"); // carl needs v1; v2 may be needed by a draft opened at this moment

        await this.RebaseAsync(carl);
        await this.CommitDraftAsync(carl, title: "v4");
        (await this.BasesAsync(id)).Should().Equal("v3");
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
        toCommit.State.Commit("setup", Now);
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
            child.State.Commit("setup", Now);
            session.Store(child);
            await session.SaveChangesAsync();
        }

        await using (var session = this.Store.LightweightSession())
        {
            var parent = (await session.LoadAsync<SalesOrder>(parentId))!;
            parent.State.Customer.Name = "Carl";
            parent.State.Commit("setup", Now);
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
        options.UseSystemTextJsonForSerialization(EnumStorage.AsString, Casing.CamelCase, json => json.AddKVState<SalesOrderState>(SalesOrderState.Schema, draftsIncludeBase: false));
        options.Schema.For<SalesOrder>().UseOptimisticConcurrency(true).Index(x => x.State.CustomerName!);
    }

    // The base is the order while nobody else has committed, and the kept snapshot afterwards.
    private static async Task<(SalesOrderDraft Draft, SalesOrder Order)> LoadDraftAsync(IDocumentSession session, Guid draftId)
    {
        var draft = (await session.LoadAsync<SalesOrderDraft>(draftId))!;
        var order = (await session.LoadAsync<SalesOrder>(draft.OrderId))!;
        if (!draft.State.TryAttachBase(order.State))
            draft.State.AttachBase((await session.LoadAsync<SalesOrderBase>(draft.BaseCommitId!.Value))!.Snapshot);
        return (draft, order);
    }

    private static async Task CommitAsync(IDocumentSession session, SalesOrder order, SalesOrderDraft draft)
    {
        var commit = draft.State.CreateCommit(Now);
        var replaced = order.State.Apply(commit)!;
        session.Store(order);
        session.Store(new SalesOrderCommit { Id = commit.CommitId, OrderId = order.Id, Commit = commit });
        session.Delete(draft);

        // Keep what this commit replaced, and delete what no draft is based on any more.
        session.Store(new SalesOrderBase { Id = replaced.LastCommitId!.Value, OrderId = order.Id, Snapshot = replaced });
        var used = await session.Query<SalesOrderDraft>().Where(x => x.OrderId == order.Id && x.Id != draft.Id).Select(x => x.BaseCommitId!.Value).ToListAsync();
        var kept = await session.Query<SalesOrderBase>().Where(x => x.OrderId == order.Id).Select(x => x.Id).ToListAsync();
        foreach (var id in kept.Where(id => !used.Contains(id))) session.Delete<SalesOrderBase>(id);
        await session.SaveChangesAsync();
    }

    private async Task<Guid> OpenDraftAsync(Guid orderId, string user)
    {
        await using var session = this.Store.LightweightSession();
        var order = (await session.LoadAsync<SalesOrder>(orderId))!;
        var draft = new SalesOrderDraft { Id = Guid.NewGuid(), OrderId = orderId, User = user, State = order.State.OpenDraft(user) };
        session.Store(draft);
        await session.SaveChangesAsync();
        return draft.Id;
    }

    private async Task CommitDraftAsync(Guid draftId, string title)
    {
        await using var session = this.Store.LightweightSession();
        var (draft, order) = await LoadDraftAsync(session, draftId);
        draft.State.Title = title;
        await CommitAsync(session, order, draft);
    }

    private async Task RebaseAsync(Guid draftId)
    {
        await using var session = this.Store.LightweightSession();
        var (draft, order) = await LoadDraftAsync(session, draftId);
        var commits = (await session.Query<SalesOrderCommit>().Where(x => x.OrderId == order.Id).ToListAsync()).ToDictionary(x => x.Id, x => x.Commit);
        var missing = new Stack<KVCommit>();
        for (var at = order.State.GetBaseCommitId(); at != draft.BaseCommitId; at = missing.Peek().PreviousCommitId) missing.Push(commits[at!.Value]);

        var overlay = draft.State.GetOverlay();
        overlay.BeginRebase(order.State.GetOverlay().Snapshot, [.. missing], SalesOrderState.Schema);
        draft.State.Recompute(overlay.FinishRebase());
        session.Store(draft);
        await session.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<string?>> BasesAsync(Guid orderId)
    {
        await using var session = this.Store.QuerySession();
        var bases = await session.Query<SalesOrderBase>().Where(x => x.OrderId == orderId).ToListAsync();
        return bases.Select(x => (string?)x.Snapshot.Data["Title"].Value).ToList();
    }

    private async Task<Guid> SaveOrderAsync(string title, string customer)
    {
        var state = KVRootNode.CreateNew<SalesOrderState>(KVOverlay.Create(SalesOrderState.Schema.NewSnapshot(), "setup"), SalesOrderState.Schema);
        state.Title = title;
        state.Customer.Name = customer;
        state.Lines.Create("a").Amount = 12.5m;
        var order = new SalesOrder { Id = Guid.NewGuid(), State = state };
        var commit = state.Commit("setup", Now);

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

    public Guid? BaseCommitId => this.State.GetBaseCommitId();
}

// The order as it was at a commit that drafts are still based on; the id is the commit's.
public sealed class SalesOrderBase
{
    public Guid Id { get; set; }

    public Guid OrderId { get; set; }

    public KVSnapshot Snapshot { get; set; } = null!;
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
