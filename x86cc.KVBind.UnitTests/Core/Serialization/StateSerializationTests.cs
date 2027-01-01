using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;
using x86cc.KVBind.Core.Serialization;

namespace x86cc.KVBind.UnitTests.Core.Serialization;

public sealed class StateSerializationTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions Json = Options(OrderState.Schema);

    [Fact]
    public void ADocument_HoldsItsPlainData_TheCopies_AndTheState()
    {
        InlineSnapshot.Validate(Text(JsonSerializer.Serialize(Committed(), Json)), """
            {
              "Id": "o1",
              "IsLocked": true,
              "State": {
                "$state": {
                  "Snapshot": {
                    "Data": {
                      "Title": {"t":"s","v":"Pumps"},
                      "Customer/Name": {"t":"s","v":"Bob"},
                      "Lines/$items": {"t":"s[]","v":["a"]},
                      "Lines/a/$type": {"t":"s","v":"LINE"},
                      "Lines/a/Amount": {"t":"d?","v":12.5}
                    }
                  }
                },
                "CustomerName": "Bob",
                "count": 1
              }
            }
            """);
    }

    [Fact]
    public void ReadingADocument_BindsItsState()
    {
        var order = Reload(Committed());

        order.IsLocked.Should().BeTrue();
        order.State.GetStatus().Should().Be(KVStateStatus.Bound);
        order.State.Title.Should().Be("Pumps");
        order.State.Lines.GetById("a")!.Amount.Should().Be(12.5m);
        order.State.CustomerName.Should().Be("Bob");
    }

    // The copies are written for searching only: reading calculates them again.
    [Fact]
    public void ACopyChangedInTheJson_IsIgnored()
    {
        var json = JsonSerializer.Serialize(Committed(), Json).Replace("\"CustomerName\":\"Bob\"", "\"CustomerName\":\"Eve\"", StringComparison.Ordinal);

        JsonSerializer.Deserialize<Order>(json, Json)!.State.CustomerName.Should().Be("Bob");
    }

    [Fact]
    public void ADraft_ShowsWhatTheUserEdited_AndKeepsItsChanges()
    {
        var order = Committed();
        var draft = Draft(order);
        draft.State.Customer.Name = "Ann's choice";
        draft.State.Lines.RemoveById("a");

        var json = JsonSerializer.Serialize(draft, Json);
        InlineSnapshot.Validate(Text(json), """
            {
              "Id": 7,
              "OrderId": "o1",
              "State": {
                "$state": {
                  "Snapshot": {
                    "Data": {
                      "Title": {"t":"s","v":"Pumps"},
                      "Customer/Name": {"t":"s","v":"Bob"},
                      "Lines/$items": {"t":"s[]","v":["a"]},
                      "Lines/a/$type": {"t":"s","v":"LINE"},
                      "Lines/a/Amount": {"t":"d?","v":12.5}
                    }
                  },
                  "Changes": {
                    "Customer/Name": {"t":"s","v":"Ann\u0027s choice"},
                    "Lines/a": {"$tombstone":true},
                    "Lines/$items": {"t":"s[]","v":[]}
                  },
                  "User": "ann"
                },
                "CustomerName": "Ann\u0027s choice",
                "count": 0
              }
            }
            """);

        var read = JsonSerializer.Deserialize<OrderDraft>(json, Json)!;
        read.State.CustomerName.Should().Be("Ann's choice");
        InlineSnapshot.Validate(KVText.Of(read.State.GetAllChanges().Changes), """
            ~ Customer/Name
            - Lines/a
            """);
        order.State.CustomerName.Should().Be("Bob", "a draft is independent of the order");
    }

    [Fact]
    public void CommittingADraft_ChangesTheStateOnly()
    {
        var order = Reload(Committed());
        var draft = Draft(order);
        draft.State.Title = "Valves";
        draft = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(draft, Json), Json)!;
        var line = order.State.Lines.GetById("a")!;

        var commit = draft.State.CreateCommit(Now);
        order.State.Apply(commit);

        commit.User.Should().Be("ann");
        order.State.Title.Should().Be("Valves");
        order.IsLocked.Should().BeTrue();
        line.Amount.Should().Be(12.5m, "objects of items that are still there stay usable");
        Reload(order).State.Title.Should().Be("Valves");
    }

    [Fact]
    public void AnOutdatedDraft_IsRebased_AlsoAcrossARequest()
    {
        var order = Committed();
        var draft = Draft(order);
        draft.State.Title = "Mine";
        order.State.Title = "Theirs";
        order.State.Customer.Name = "Carl";
        var theirs = order.State.Commit(Now);

        ((Action)(() => order.State.Apply(draft.State.CreateCommit(Now)))).Should().Throw<InvalidOperationException>().WithMessage("*commit chain*");
        draft.State.GetOverlay().BeginRebase(order.State.GetOverlay().Snapshot, [theirs], OrderState.Schema);

        var json = JsonSerializer.Serialize(draft, Json);
        JsonNode.Parse(json)!["State"]!.AsObject().ContainsKey("CustomerName").Should().BeFalse("nothing can be calculated in the middle of a rebase");
        draft = JsonSerializer.Deserialize<OrderDraft>(json, Json)!;
        draft.State.GetStatus().Should().Be(KVStateStatus.Rebasing);
        ((Action)(() => draft.State.Title = "x")).Should().Throw<InvalidOperationException>().WithMessage("*being rebased*");

        draft.State.GetOverlay().ResolveConflict("Title", KVConflictResolution.Ours);
        var rebase = draft.State.GetOverlay().FinishRebase();
        draft.State.Bind().Recompute(rebase);

        order.State.Apply(draft.State.CreateCommit(Now));
        order.State.Title.Should().Be("Mine");
        order.State.CustomerName.Should().Be("Carl");
    }

    [Fact]
    public void UncommittedChanges_AreNotSavedWithTheDocument()
    {
        var order = Committed();
        order.State.Title = "sneaky";

        ((Action)(() => JsonSerializer.Serialize(order, Json))).Should().Throw<InvalidOperationException>().WithMessage("*not committed*");

        order.State.Commit(Now);
        Reload(order).State.Title.Should().Be("sneaky");
    }

    [Fact]
    public void AnInvalidState_IsNotCommitted()
    {
        var order = Committed();
        order.State.Title = new string('x', 21);

        ((Action)(() => order.State.Commit(Now))).Should().Throw<KVChangeSetValidationException>();
        order.State.GetOverlay().HasChanges.Should().BeTrue();
    }

    // ── Migrations ───────────────────────────────────────────────────────────

    [Fact]
    public void PendingMigrations_RunWhenTheApplicationSaysSo()
    {
        var json = JsonSerializer.Serialize(Committed(), Json);
        var migrated = Options(OrderState.Build([Retitle("m1")]));

        var order = JsonSerializer.Deserialize<Order>(json, migrated)!;

        order.IsLocked.Should().BeTrue("the rest of the document can be used");
        order.State.GetStatus().Should().Be(KVStateStatus.NeedsMigration);
        ((Action)(() => _ = order.State.Title)).Should().Throw<InvalidOperationException>().WithMessage("*Call Migrate()*");
        ((Action)(() => _ = order.State.Lines.Count())).Should().Throw<InvalidOperationException>("an empty list would be a lie");
        ((Action)(() => order.State.Bind())).Should().Throw<InvalidOperationException>();
        ((Action)(() => JsonSerializer.Serialize(order, migrated))).Should().Throw<InvalidOperationException>().WithMessage("*before it is bound*");

        var commits = order.State.Migrate();

        commits.Select(commit => commit.MigrationId).Should().Equal("m1");
        order.State.Title.Should().Be("Migrated");
        var again = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(order, migrated), migrated)!;
        again.State.GetOverlay().BaseCommitId.Should().Be(commits[0].CommitId);
        again.State.Migrate().Should().BeEmpty();
    }

    [Fact]
    public async Task AMigrationThatPreparesData_RunsAsABatch()
    {
        var json = JsonSerializer.Serialize(Committed(), Json);
        var definition = OrderState.Build(
        [
            Retitle("m1"),
            KVMigration.Define("m2", steps => steps
                .Prepare((_, _) => Task.FromResult<object?>("Fetched"))
                .Backfill(KVTarget.Root.Seg("Title"), view => view.Context.PreparedAs<string>(), overwrite: true)),
        ]);

        var order = JsonSerializer.Deserialize<Order>(json, Options(definition))!;

        ((Action)(() => order.State.Migrate())).Should().Throw<InvalidOperationException>().WithMessage("*MigrateBatchAsync*");

        var results = await KVMigrator.MigrateBatchAsync([new KVMigrationSubject { Key = order.Id, Snapshot = order.State.GetOverlay().Snapshot }], definition);
        order.State.Bind();

        results.Single().Commits.Select(commit => commit.MigrationId).Should().Equal("m1", "m2");
        order.State.Title.Should().Be("Fetched");
    }

    [Fact]
    public void ADraftFromBeforeAMigration_MovesOntoTheMigratedOrder()
    {
        var old = Committed();
        var oldDraft = Draft(old);
        oldDraft.State.Customer.Name = "Ann's choice";
        var (orderJson, draftJson) = (JsonSerializer.Serialize(old, Json), JsonSerializer.Serialize(oldDraft, Json));
        var migrated = Options(OrderState.Build([Retitle("m1")]));
        var order = JsonSerializer.Deserialize<Order>(orderJson, migrated)!;

        var draft = JsonSerializer.Deserialize<OrderDraft>(draftJson, migrated)!;
        draft.State.GetStatus().Should().Be(KVStateStatus.NeedsMigration);
        ((Action)(() => _ = draft.State.Title)).Should().Throw<InvalidOperationException>().WithMessage("*MigrateDraft*");

        ((Action)(() => draft.State.Migrate())).Should().Throw<InvalidOperationException>().WithMessage("*MigrateDraft*");
        order.State.Migrate();
        draft.State.MigrateDraft(order.State).Outcome.Should().Be(KVDraftMigrationOutcome.Rebased);

        draft.State.Title.Should().Be("Migrated");
        draft.State.CustomerName.Should().Be("Ann's choice");
        draft = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(draft, migrated), migrated)!;
        order.State.Apply(draft.State.CreateCommit(Now));
        order.State.CustomerName.Should().Be("Ann's choice");
    }

    // ── Inheritance ──────────────────────────────────────────────────────────

    [Fact]
    public void AChild_IsBoundWithItsParent()
    {
        var definition = OrderState.Build([], inheritCustomer: true);
        var json = Options(definition);
        var parent = Committed(definition);
        var child = new Order { Id = "child", State = parent.State.CreateChild<OrderState>() };
        child.State.Commit(Now);

        var read = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(child, json), json)!;
        read.State.GetStatus().Should().Be(KVStateStatus.NeedsParent);
        ((Action)(() => read.State.Bind())).Should().Throw<InvalidOperationException>().WithMessage("*parent*");

        ((Action)(() => read.State.Bind(parent.State.OpenDraft("ann")))).Should().Throw<InvalidOperationException>("only what the parent committed is inherited");

        read.State.Bind(parent.State);
        read.State.CustomerName.Should().Be("Bob");
        ((Action)(() => read.State.Customer.Name = "x")).Should().Throw<InvalidOperationException>().WithMessage("*read-only*");

        read = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(read, json), json)!;
        read.State.Bind(parent.State.GetOverlay().Snapshot).CustomerName.Should().Be("Bob", "the parent's snapshot will do as well");
    }

    [Fact]
    public void AChildsDraft_IsBoundWithTheParentToo_AndCommitted()
    {
        var definition = OrderState.Build([], inheritCustomer: true);
        var json = Options(definition);
        var parent = Committed(definition);
        var child = new Order { Id = "child", State = parent.State.CreateChild<OrderState>() };
        child.State.Commit(Now);
        var draft = Draft(child);
        draft.State.Title = "Child's own";

        draft = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(draft, json), json)!;
        draft.State.GetStatus().Should().Be(KVStateStatus.NeedsParent);
        parent.State.Customer.Name = "Carl";
        parent.State.Commit(Now);
        draft.State.Bind(parent.State);

        draft.State.CustomerName.Should().Be("Carl", "a child follows its parent");
        var commit = draft.State.CreateCommit(Now);
        commit.Changes.Keys.Should().Equal("Title");
        child.State.Apply(commit);
        child.State.Title.Should().Be("Child's own");
    }

    [Fact]
    public void ADetachedChild_NeedsNoParentAnyMore()
    {
        var definition = OrderState.Build([], inheritCustomer: true);
        var json = Options(definition);
        var child = new Order { Id = "child", State = Committed(definition).State.CreateChild<OrderState>() };
        child.State.Commit(Now);

        child.State.Detach();
        child.State.Commit(Now);

        var read = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(child, json), json)!;
        read.State.GetStatus().Should().Be(KVStateStatus.Bound);
        read.State.CustomerName.Should().Be("Bob");
    }

    [Fact]
    public void AParentThatNeedsMigrating_IsRejected()
    {
        var old = OrderState.Build([], inheritCustomer: true);
        var parent = Committed(old);
        var child = new Order { Id = "child", State = parent.State.CreateChild<OrderState>() };
        child.State.Commit(Now);
        var (parentJson, childJson) = (JsonSerializer.Serialize(parent, Options(old)), JsonSerializer.Serialize(child, Options(old)));
        var migrated = Options(OrderState.Build([Retitle("m1")], inheritCustomer: true));
        parent = JsonSerializer.Deserialize<Order>(parentJson, migrated)!;
        child = JsonSerializer.Deserialize<Order>(childJson, migrated)!;

        child.State.Migrate().Should().HaveCount(1);
        child.State.GetStatus().Should().Be(KVStateStatus.NeedsParent, "migrating does not replace the parent");
        ((Action)(() => child.State.Bind(parent.State))).Should().Throw<InvalidOperationException>().WithMessage("*Migrate()*");

        parent.State.Migrate();
        child.State.Bind(parent.State).CustomerName.Should().Be("Bob");
    }

    // ── Setting up ───────────────────────────────────────────────────────────

    [Fact]
    public void ASettablePropertyThatWouldNotBeSaved_IsRejectedAtOnce()
    {
        var builder = new KVBindBuilder<CarelessState>();
        builder.Collection(x => x.Lines, lines => lines.Item<CarelessLine>("LINE", _ => { }));
        var definition = builder.Build();

        ((Action)(() => new JsonSerializerOptions().AddKVState<CarelessState>(definition)))
            .Should().Throw<InvalidOperationException>().WithMessage("*CarelessState.Notes, CarelessLine.Remark*");
    }

    [Fact]
    public void ADraft_IsNotUsedAsTheCommittedState()
    {
        var order = Committed();
        var draft = Draft(order);

        ((Action)(() => draft.State.Commit(Now))).Should().Throw<InvalidOperationException>().WithMessage("*is a draft*");
        ((Action)(() => draft.State.OpenDraft("bob"))).Should().Throw<InvalidOperationException>();
    }

    // Forgotten OpenDraft: the edit would change the order's own state, and is not saved as a draft.
    [Fact]
    public void TheCommittedStateInADraftDocument_CannotBeSavedOnceItIsEdited()
    {
        var draft = new OrderDraft { State = Committed().State };
        draft.State.Title = "x";

        ((Action)(() => JsonSerializer.Serialize(draft, Json))).Should().Throw<InvalidOperationException>().WithMessage("*OpenDraft*");
    }

    [Fact]
    public void AStateWithoutData_SaysSo()
    {
        new OrderState().GetStatus().Should().Be(KVStateStatus.Empty);
        ((Action)(() => JsonSerializer.Serialize(new Order { State = new OrderState() }, Json))).Should().Throw<InvalidOperationException>().WithMessage("*holds no data*");
        JsonSerializer.Deserialize<Order>("""{"Id":"o1","State":{}}""", Json)!.State.GetStatus().Should().Be(KVStateStatus.Empty);
    }

    [Fact]
    public void TheNamingPolicyOfTheApplication_AppliesAroundTheData()
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web).AddKVState<OrderState>(OrderState.Schema);

        var text = JsonSerializer.Serialize(Committed(), json);

        text.Should().Contain("\"customerName\":\"Bob\"").And.Contain("\"Customer/Name\":{");
        JsonSerializer.Deserialize<Order>(text, json)!.State.Title.Should().Be("Pumps");
    }

    private static KVMigration Retitle(string id) =>
        KVMigration.Define(id, steps => steps.Backfill(KVTarget.Root.Seg("Title"), _ => "Migrated", overwrite: true));

    private static JsonSerializerOptions Options(KVNodeDefinition definition) => new JsonSerializerOptions().AddKVState<OrderState>(definition);

    private static Order Reload(Order order) => JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(order, Json), Json)!;

    private static OrderDraft Draft(Order order) => new()
    {
        Id = 7,
        OrderId = order.Id,
        State = order.State.OpenDraft("ann"),
    };

    private static Order Committed(KVNodeDefinition? definition = null)
    {
        definition ??= OrderState.Schema;
        var state = KVRootNode.CreateNew<OrderState>(KVOverlay.Create(definition.NewSnapshot(), "bob"), definition);
        state.Title = "Pumps";
        state.Customer.Name = "Bob";
        state.Lines.Create("a").Amount = 12.5m;
        state.Commit(Now);
        return new Order { Id = "o1", IsLocked = true, State = state };
    }

    // The JSON without the snapshot's times and ids, one stored value per line.
    private static SnapshotText Text(string json)
    {
        var node = JsonNode.Parse(json)!;
        var snapshot = node["State"]!["$state"]!["Snapshot"]!.AsObject();
        foreach (var name in snapshot.Select(property => property.Key).Where(name => name != "Data").ToList()) snapshot.Remove(name);
        var lines = new List<string>();
        Write(node, string.Empty, string.Empty, last: true);
        return new SnapshotText(string.Join('\n', lines));

        void Write(JsonNode? value, string indent, string name, bool last)
        {
            var end = last ? string.Empty : ",";
            if (value is not JsonObject { Count: > 0 } properties || properties.ContainsKey("t") || properties.ContainsKey("$tombstone"))
            {
                lines.Add($"{indent}{name}{value?.ToJsonString() ?? "null"}{end}");
                return;
            }

            lines.Add($"{indent}{name}{{");
            var index = 0;
            foreach (var (key, child) in properties) Write(child, indent + "  ", $"\"{key}\": ", ++index == properties.Count);
            lines.Add($"{indent}}}{end}");
        }
    }
}
