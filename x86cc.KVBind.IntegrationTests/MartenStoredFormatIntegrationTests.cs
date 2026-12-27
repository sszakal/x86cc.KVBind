using AwesomeAssertions;
using Marten;
using x86cc.KVBind.Core.Model;
using x86cc.KVBind.IntegrationTests.Fixtures;
using x86cc.KVBind.IntegrationTests.Persistence;

namespace x86cc.KVBind.IntegrationTests;

public sealed class MartenStoredFormatIntegrationTests : PostgresMartenTestBase
{
    [Fact]
    public async Task StoredValues_AreCompact_WithTheTypeFirst()
    {
        var id = Guid.NewGuid();
        await using (var session = this.Store.LightweightSession())
        {
            var snapshot = new KVSnapshot { Data = { ["Title"] = "Pump", ["Count"] = new KVValue<int>(3) } };
            session.Store(new IntegrationSnapshotDocument { Id = id, Snapshot = snapshot });
            await session.SaveChangesAsync();
        }

        await using var query = this.Store.QuerySession();
        var json = await query.Json.FindByIdAsync<IntegrationSnapshotDocument>(id);

        // jsonb orders keys itself; "t" before "v" lets each value be read in one pass.
        json.Should().Contain("""{"t": "s", "v": "Pump"}""").And.Contain("""{"t": "i", "v": 3}""");
    }
}
