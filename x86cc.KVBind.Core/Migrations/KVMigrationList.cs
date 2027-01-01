using System;
using System.Collections.Generic;
using System.Linq;

namespace x86cc.KVBind.Core.Migrations;

/// <summary>
/// Migrations in the order they were registered, which is the order they run in. Data remembers the id of the last
/// one it had: everything registered after that is pending. The ids themselves are never interpreted or compared.
/// </summary>
internal sealed class KVMigrationList
{
    private readonly KVMigration[] migrations;
    private readonly Dictionary<string, int> positions = new(StringComparer.Ordinal);

    public KVMigrationList(IEnumerable<KVMigration> migrations)
    {
        this.migrations = migrations.ToArray();
        for (var i = 0; i < this.migrations.Length; i++)
        {
            if (!this.positions.TryAdd(this.migrations[i].Id, i))
                throw new InvalidOperationException($"A migration with the id '{this.migrations[i].Id}' is already registered.");
        }
    }

    public int Count => this.migrations.Length;

    /// <summary>The id new data starts with; null without migrations.</summary>
    public string? Last => this.migrations.Length == 0 ? null : this.migrations[^1].Id;

    public KVMigration this[int position] => this.migrations[position];

    /// <summary>Whether the migration is registered; null (the data had none) always counts.</summary>
    public bool Knows(string? lastMigration) => lastMigration is null || this.positions.ContainsKey(lastMigration);

    /// <summary>How many migrations the data has had: the position of the first pending one.</summary>
    public int CountApplied(string? lastMigration)
    {
        if (lastMigration is null) return 0;
        if (this.positions.TryGetValue(lastMigration, out var position)) return position + 1;

        throw new InvalidOperationException(
            $"The data last had the migration '{lastMigration}', which is not registered. It was stored by a newer version of the application, or the migration was removed or renamed.");
    }
}
