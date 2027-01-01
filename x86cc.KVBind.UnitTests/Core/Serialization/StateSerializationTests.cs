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

    // Drafts share their base, which takes more steps than when each includes it.
    private static readonly JsonSerializerOptions Json = Options(OrderState.Schema);

    private static readonly JsonSerializerOptions JsonWithBase = new JsonSerializerOptions().AddKVState<OrderState>(OrderState.Schema);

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
                  "BaseCommitId": "(the last commit)",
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
        read.State.GetStatus().Should().Be(KVStateStatus.NeedsBase);
        read.State.GetBaseCommitId().Should().Be(order.State.GetBaseCommitId());
        ((Action)(() => _ = read.State.Title)).Should().Throw<InvalidOperationException>().WithMessage("*Attach the snapshot*");
        ((Action)(() => JsonSerializer.Serialize(read, Json))).Should().Throw<InvalidOperationException>();
        read.State.TryAttachBase(order.State).Should().BeTrue();
        read.State.CustomerName.Should().Be("Ann's choice");
        InlineSnapshot.Validate(KVText.Of(read.State.GetAllChanges().Changes), """
            ~ Customer/Name
            - Lines/a
            """);
        order.State.CustomerName.Should().Be("Bob", "a draft is independent of the order");
    }

    [Fact]
    public void ADraftThatIncludesItsBase_IsReadByItself_AlsoBehindAndInTheMiddleOfARebase()
    {
        var order = Committed();
        var draft = Draft(order);
        draft.State.Title = "Mine";
        order.State.Title = "Theirs";
        var theirs = order.State.Commit("bob", Now);

        draft = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(draft, JsonWithBase), JsonWithBase)!;
        draft.State.GetStatus().Should().Be(KVStateStatus.Bound);
        draft.State.Title.Should().Be("Mine");
        draft.State.TryAttachBase(order.State).Should().BeTrue("it has its base, so the same code serves both kinds");

        draft.State.GetOverlay().BeginRebase(order.State.GetOverlay().Snapshot, [theirs], OrderState.Schema);
        draft = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(draft, JsonWithBase), JsonWithBase)!;
        draft.State.GetStatus().Should().Be(KVStateStatus.Rebasing);
        draft.State.GetOverlay().Conflicts.Should().ContainSingle();
    }

    [Fact]
    public void AnApplicationCanSwitch_BetweenIncludedAndSharedBases()
    {
        var order = Committed();
        var draft = Draft(order);
        draft.State.Title = "Mine";

        var shared = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(draft, Json), JsonWithBase)!;
        shared.State.TryAttachBase(order.State).Should().BeTrue();
        var included = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(shared, JsonWithBase), Json)!;

        included.State.Title.Should().Be("Mine");
        JsonNode.Parse(JsonSerializer.Serialize(included, Json))!["State"]!["$state"]!["Snapshot"].Should().BeNull();
    }

    [Fact]
    public void CommittingADraft_ChangesTheStateOnly()
    {
        var order = Reload(Committed());
        var draft = Draft(order);
        draft.State.Title = "Valves";
        draft = Reload(draft, order);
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
        var theirs = order.State.Commit("bob", Now, out var replaced);

        ((Action)(() => order.State.Apply(draft.State.CreateCommit(Now)))).Should().Throw<InvalidOperationException>().WithMessage("*commit chain*");
        draft.State.GetOverlay().BeginRebase(order.State.GetOverlay().Snapshot, [theirs], OrderState.Schema);

        var json = JsonSerializer.Serialize(draft, Json);
        JsonNode.Parse(json)!["State"]!.AsObject().ContainsKey("CustomerName").Should().BeFalse("nothing can be calculated in the middle of a rebase");
        draft = JsonSerializer.Deserialize<OrderDraft>(json, Json)!;
        draft.State.TryAttachBase(order.State).Should().BeFalse("the order has moved on");
        ((Action)(() => draft.State.AttachBase(order.State.GetOverlay().Snapshot))).Should().Throw<ArgumentException>();
        draft.State.AttachBase(replaced!);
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
    public void TheReplacedSnapshot_IsTheStateBeforeTheCommit()
    {
        var order = new Order { State = KVRootNode.CreateNew<OrderState>(KVOverlay.Create(OrderState.Schema.NewSnapshot(), "bob"), OrderState.Schema) };
        order.State.Title = "one";
        order.State.Commit("bob", Now, out var none);
        none.Should().BeNull("nothing can be based on an order that was not committed yet");
        var first = order.State.GetBaseCommitId();
        var (ann, ben) = (Draft(order), Draft(order));
        ann.State.Title = "two";

        var replaced = order.State.Apply(ann.State.CreateCommit(Now))!;

        replaced.LastCommitId.Should().Be(first);
        replaced.Data["Title"].Value.Should().Be("one");
        ben = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(ben, Json), Json)!;
        ben.State.AttachBase(replaced);
        ben.State.Title = "ben's";
        replaced.Data["Title"].Value.Should().Be("one", "drafts share it, and none changes it");
    }

    [Fact]
    public void UncommittedChanges_AreNotSavedWithTheDocument()
    {
        var order = Committed();
        order.State.Title = "sneaky";

        ((Action)(() => JsonSerializer.Serialize(order, Json))).Should().Throw<InvalidOperationException>().WithMessage("*not committed*");

        order.State.Commit("bob", Now);
        Reload(order).State.Title.Should().Be("sneaky");
    }

    // The JSON of a committed state says nothing about who edits it now.
    [Fact]
    public void ACommitWithoutADraft_NamesItsAuthor()
    {
        var order = Reload(Committed());
        order.State.Title = "Valves";

        var commit = order.State.Commit("ann", Now);

        commit.User.Should().Be("ann");
        order.State.GetOverlay().Snapshot.ModifiedBy.Should().Be("ann");
    }

    [Fact]
    public void AnInvalidState_IsNotCommitted()
    {
        var order = Committed();
        order.State.Title = new string('x', 21);

        ((Action)(() => order.State.Commit("bob", Now))).Should().Throw<KVChangeSetValidationException>();
        order.State.GetOverlay().HasChanges.Should().BeTrue();
    }

    // ── Migrations ───────────────────────────────────────────────────────────

    [Fact]
    public async Task PendingMigrations_RunWhenTheApplicationSaysSo()
    {
        var json = JsonSerializer.Serialize(Committed(), Json);
        var migrated = Options(OrderState.Build([Retitle("m1")]));

        var order = JsonSerializer.Deserialize<Order>(json, migrated)!;

        order.IsLocked.Should().BeTrue("the rest of the document can be used");
        order.State.GetStatus().Should().Be(KVStateStatus.NeedsMigration);
        ((Action)(() => _ = order.State.Title)).Should().Throw<InvalidOperationException>().WithMessage("*KVDocuments.MigrateAsync*");
        ((Action)(() => _ = order.State.Lines.Count())).Should().Throw<InvalidOperationException>("an empty list would be a lie");
        ((Action)(() => order.State.Bind())).Should().Throw<InvalidOperationException>();
        ((Action)(() => JsonSerializer.Serialize(order, migrated))).Should().Throw<InvalidOperationException>().WithMessage("*before it is bound*");

        var commits = (await KVDocuments.MigrateAsync([order]))[0].Commits;

        commits.Select(commit => commit.MigrationId).Should().Equal("m1");
        order.State.Title.Should().Be("Migrated");
        var again = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(order, migrated), migrated)!;
        again.State.GetOverlay().BaseCommitId.Should().Be(commits[0].CommitId);
        (await KVDocuments.MigrateAsync([again]))[0].Commits.Should().BeEmpty();
    }

    [Fact]
    public async Task AMigrationThatPreparesData_RunsOnceForAllStates()
    {
        var calls = new List<string>();
        var definition = OrderState.Build([Retitle("m1"), Fetch("m2", calls)]);
        var json = Options(definition);
        var one = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(Committed(), Json), json)!;
        var two = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(Committed(), Json), json)!;
        var current = Committed(definition);
        (one.Id, current.Id, two.Id) = ("one", "current", "two");

        var results = await KVDocuments.MigrateAsync([one, current, two]);

        calls.Should().Equal("m2: one two");
        results.Select(result => $"{result.Document.Id}: {string.Join(' ', result.Commits.Select(commit => commit.MigrationId))}").Should().Equal("one: m1 m2", "current: ", "two: m1 m2");
        one.State.Title.Should().Be("m2 one");
        two.State.Title.Should().Be("m2 two");
        current.State.Title.Should().Be("Pumps");
        one.State.GetOverlay().BaseCommitId.Should().Be(results[0].Commits[^1].CommitId);
    }

    [Fact]
    public async Task AChildAndItsParent_AreMigratedTogether()
    {
        var calls = new List<string>();
        var old = OrderState.Build([], inheritCustomer: true);
        var name = KVMigration.Define("m2", steps => steps.Backfill(KVTarget.Root.Seg("Customer").Seg("Name"), _ => "Carl", overwrite: true));
        var json = Options(OrderState.Build([Fetch("m1", calls), name], inheritCustomer: true));
        var parent = Committed(old);
        var child = new Order { Id = "child", State = parent.State.CreateChild<OrderState>() };
        child.State.Commit("bob", Now);
        parent = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(parent, Options(old)), json)!;
        child = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(child, Options(old)), json)!;

        var results = await KVDocuments.MigrateAsync([child, parent]);

        calls.Should().Equal("m1: child o1");
        child.State.GetStatus().Should().Be(KVStateStatus.NeedsParent);
        child.State.Bind(parent.State).CustomerName.Should().Be("Carl");
        child.State.Title.Should().Be("m1 child");
        results[0].Commits.SelectMany(commit => commit.Changes.Keys).Should().Equal("Title");
        results[1].Commits.SelectMany(commit => commit.Changes.Keys).Should().Equal("Title", "Customer/Name");
    }

    [Fact]
    public async Task AKeyOfAnotherTypeAndName_ReachesThePreparePhase()
    {
        var calls = new List<string>();
        var json = Options(OrderState.Build([Fetch("m1", calls)]));
        var order = new NumberedOrder { Number = 42, State = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(Committed(), Json), json)!.State };

        var (document, commits) = (await KVDocuments.MigrateAsync([order]))[0];

        document.Should().BeSameAs(order);
        commits.Should().HaveCount(1);
        order.State.Title.Should().Be("m1 42");
        JsonSerializer.Serialize(order, json).Should().StartWith("""{"Number":42,"State":{""", "the interface adds nothing to the document");
    }

    // Two drafts of one aggregate have the same key.
    [Fact]
    public async Task Drafts_ArePreparedToo_OnceForAll()
    {
        var calls = new List<string>();
        var json = Options(OrderState.Build([Fetch("m1", calls)]));
        var stored = Committed();
        var order = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(stored, Json), json)!;
        var old = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(stored, Json), Json)!;
        var drafts = new[] { "Ann", "Ben" }.Select(name =>
        {
            var draft = Draft(old);
            draft.State.Customer.Name = name;
            return JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(draft, Json), json)!.State;
        }).ToList();
        drafts.ForEach(draft => draft.AttachBase(old.State.GetOverlay().Snapshot));
        await ((Func<Task>)(() => KVDocuments.MigrateDraftsAsync(order, [drafts[0]]))).Should().ThrowAsync<InvalidOperationException>("the order comes first");
        await KVDocuments.MigrateAsync([order]);

        await KVDocuments.MigrateDraftsAsync(order, drafts);

        calls.Should().Equal("m1: o1", "m1: o1 o1");
        drafts.Select(draft => $"{draft.Title} {draft.CustomerName}").Should().Equal("m1 o1 Ann", "m1 o1 Ben");
        await ((Func<Task>)(() => KVDocuments.MigrateDraftsAsync(order, [order.State]))).Should().ThrowAsync<InvalidOperationException>().WithMessage("*is no draft*");
    }

    [Fact]
    public async Task WhenPreparingFails_NothingHasChanged_AndItCanBeTriedAgain()
    {
        var isDown = true;
        var definition = OrderState.Build(
        [
            Retitle("m1"),
            KVMigration.Define("m2", steps => steps.Prepare((_, _) => isDown ? throw new TimeoutException() : Task.FromResult<object?>(null)).Backfill(KVTarget.Root.Seg("Title"), _ => "m2", overwrite: true)),
        ]);
        var order = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(Committed(), Json), Options(definition))!;

        await ((Func<Task>)(() => KVDocuments.MigrateAsync([order]))).Should().ThrowAsync<TimeoutException>();
        order.State.GetStatus().Should().Be(KVStateStatus.NeedsMigration);
        order.State.GetOverlay().Snapshot.LastMigration.Should().BeNull("m1 had run, but its commit would be lost");

        isDown = false;
        (await KVDocuments.MigrateAsync([order]))[0].Commits.Should().HaveCount(2);
        order.State.Title.Should().Be("m2");
    }

    [Fact]
    public async Task AStateWhoseSnapshotWasMigratedDirectly_IsReadyToBind()
    {
        var definition = OrderState.Build([Retitle("m1")]);
        var order = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(Committed(), Json), Options(definition))!;

        await KVMigrator.MigrateBatchAsync([new KVMigrationSubject { Key = order.Id, Snapshot = order.State.GetOverlay().Snapshot }], definition);

        order.State.GetStatus().Should().Be(KVStateStatus.ReadyToBind);
        ((Action)(() => _ = order.State.Title)).Should().Throw<InvalidOperationException>().WithMessage("*Call Bind()*");
        order.State.Bind().Title.Should().Be("Migrated");
    }

    [Fact]
    public async Task ADraftFromBeforeAMigration_MovesOntoTheMigratedOrder()
    {
        var old = Committed();
        var oldDraft = Draft(old);
        oldDraft.State.Customer.Name = "Ann's choice";
        var (orderJson, draftJson) = (JsonSerializer.Serialize(old, Json), JsonSerializer.Serialize(oldDraft, Json));
        var migrated = Options(OrderState.Build([Retitle("m1")]));
        var order = JsonSerializer.Deserialize<Order>(orderJson, migrated)!;

        var draft = JsonSerializer.Deserialize<OrderDraft>(draftJson, migrated)!;
        var unmigrated = order.State.GetOverlay().Snapshot.Clone();
        draft.State.AttachBase(unmigrated);
        draft.State.GetStatus().Should().Be(KVStateStatus.NeedsMigration);
        ((Action)(() => _ = draft.State.Title)).Should().Throw<InvalidOperationException>().WithMessage("*MigrateDraft*");

        await ((Func<Task>)(() => KVDocuments.MigrateAsync([new Order { State = draft.State }]))).Should().ThrowAsync<InvalidOperationException>().WithMessage("*MigrateDraft*");
        var migratedOrder = (await KVDocuments.MigrateAsync([order]))[0];
        migratedOrder.Replaced!.LastCommitId.Should().Be(unmigrated.LastCommitId, "drafts that are not open now need it later");
        (await KVDocuments.MigrateDraftsAsync(order, [draft.State]))[0].Outcome.Should().Be(KVDraftMigrationOutcome.Rebased);

        draft.State.Title.Should().Be("Migrated");
        draft.State.CustomerName.Should().Be("Ann's choice");
        draft = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(draft, migrated), migrated)!;
        draft.State.TryAttachBase(order.State).Should().BeTrue("it is based on the migrated order now");
        order.State.Apply(draft.State.CreateCommit(Now));
        order.State.CustomerName.Should().Be("Ann's choice");
    }

    // While a new version is being rolled out, the old one still runs and finds what the new one has stored.
    [Fact]
    public async Task ADocumentFromANewerVersion_DoesNotKeepTheOthersFromBeingRead()
    {
        var newer = Options(OrderState.Build([Retitle("future")]));
        var migrated = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(Committed(), Json), newer)!;
        await KVDocuments.MigrateAsync([migrated]);
        var found = $"[{JsonSerializer.Serialize(Committed(), Json)},{JsonSerializer.Serialize(migrated, newer)}]";

        var orders = JsonSerializer.Deserialize<List<Order>>(found, Json)!;

        orders[0].State.Title.Should().Be("Pumps");
        orders[1].IsLocked.Should().BeTrue();
        orders[1].State.GetStatus().Should().Be(KVStateStatus.FromNewerVersion);
        ((Action)(() => _ = orders[1].State.Title)).Should().Throw<InvalidOperationException>().WithMessage("*'future'*newer version*");
        ((Action)(() => orders[1].State.Bind())).Should().Throw<InvalidOperationException>();
        ((Action)(() => JsonSerializer.Serialize(orders[1], Json))).Should().Throw<InvalidOperationException>("this version cannot know what it would save");
        (await KVDocuments.MigrateAsync(orders)).Select(order => order.Commits.Count).Should().Equal([0, 0], "nor does it keep the others from being migrated");
        orders[1].State.GetStatus().Should().Be(KVStateStatus.FromNewerVersion);
    }

    [Fact]
    public async Task ADraftFromANewerVersion_SaysSoToo()
    {
        var newer = new JsonSerializerOptions().AddKVState<OrderState>(OrderState.Build([Retitle("future")]));
        var order = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(Committed(), Json), newer)!;
        await KVDocuments.MigrateAsync([order]);

        var draft = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(Draft(order), newer), JsonWithBase)!;

        draft.State.GetStatus().Should().Be(KVStateStatus.FromNewerVersion);
    }

    // ── Inheritance ──────────────────────────────────────────────────────────

    [Fact]
    public void AChild_IsBoundWithItsParent()
    {
        var definition = OrderState.Build([], inheritCustomer: true);
        var json = Options(definition);
        var parent = Committed(definition);
        var child = new Order { Id = "child", State = parent.State.CreateChild<OrderState>() };
        child.State.Commit("bob", Now);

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
        child.State.Commit("bob", Now);
        var draft = Draft(child);
        draft.State.Title = "Child's own";

        draft = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(draft, json), json)!;
        draft.State.TryAttachBase(child.State).Should().BeTrue();
        draft.State.GetStatus().Should().Be(KVStateStatus.NeedsParent);
        parent.State.Customer.Name = "Carl";
        parent.State.Commit("bob", Now);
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
        child.State.Commit("bob", Now);

        child.State.Detach();
        child.State.Commit("bob", Now);

        var read = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(child, json), json)!;
        read.State.GetStatus().Should().Be(KVStateStatus.Bound);
        read.State.CustomerName.Should().Be("Bob");
    }

    [Fact]
    public async Task AParentThatNeedsMigrating_IsRejected()
    {
        var old = OrderState.Build([], inheritCustomer: true);
        var parent = Committed(old);
        var child = new Order { Id = "child", State = parent.State.CreateChild<OrderState>() };
        child.State.Commit("bob", Now);
        var (parentJson, childJson) = (JsonSerializer.Serialize(parent, Options(old)), JsonSerializer.Serialize(child, Options(old)));
        var migrated = Options(OrderState.Build([Retitle("m1")], inheritCustomer: true));
        parent = JsonSerializer.Deserialize<Order>(parentJson, migrated)!;
        child = JsonSerializer.Deserialize<Order>(childJson, migrated)!;

        (await KVDocuments.MigrateAsync([child]))[0].Commits.Should().HaveCount(1);
        child.State.GetStatus().Should().Be(KVStateStatus.NeedsParent, "migrating does not replace the parent");
        ((Action)(() => child.State.Bind(parent.State))).Should().Throw<InvalidOperationException>().WithMessage("*KVDocuments.MigrateAsync*");

        await KVDocuments.MigrateAsync([parent]);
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
            .Should().Throw<InvalidOperationException>().WithMessage("*CarelessState.Notes, CarelessState.Secret, CarelessLine.Remark*");
    }

    [Fact]
    public void ADraft_IsNotUsedAsTheCommittedState()
    {
        var order = Committed();
        var draft = Draft(order);

        ((Action)(() => draft.State.Commit("bob", Now))).Should().Throw<InvalidOperationException>().WithMessage("*is a draft*");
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

    // Gives every state a title made of its key, prepared for all of them at once.
    private static KVMigration Fetch(string id, List<string> calls) => KVMigration.Define(id, steps => steps
        .Prepare((subjects, _) =>
        {
            calls.Add($"{id}: {string.Join(' ', subjects.Select(subject => subject.Key))}");
            return Task.FromResult<object?>(subjects.Select(subject => subject.Key).Distinct().ToDictionary(key => key, key => $"{id} {key}"));
        })
        .Backfill(KVTarget.Root.Seg("Title"), view => view.Context.PreparedAs<Dictionary<object, string>>()[view.Context.Key], overwrite: true));

    private static JsonSerializerOptions Options(KVNodeDefinition definition) => new JsonSerializerOptions().AddKVState<OrderState>(definition, draftsIncludeBase: false);

    private static Order Reload(Order order) => JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(order, Json), Json)!;

    private static OrderDraft Reload(OrderDraft draft, Order order)
    {
        var read = JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(draft, Json), Json)!;
        read.State.TryAttachBase(order.State).Should().BeTrue();
        return read;
    }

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
        state.Commit("bob", Now);
        return new Order { Id = "o1", IsLocked = true, State = state };
    }

    // The JSON without the snapshot's times and ids, one stored value per line.
    private static SnapshotText Text(string json)
    {
        var node = JsonNode.Parse(json)!;
        var state = node["State"]!["$state"]!;
        if (state["BaseCommitId"] is not null) state["BaseCommitId"] = "(the last commit)";
        if (state["Snapshot"]?.AsObject() is { } snapshot)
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
