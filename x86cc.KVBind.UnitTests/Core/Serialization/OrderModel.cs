using System.Text.Json.Serialization;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;
using x86cc.KVBind.Core.Serialization;

namespace x86cc.KVBind.UnitTests.Core.Serialization;

// The document: what describes how the application handles the order is plain, what describes the order is in State.
public sealed class Order : IKVDocument<string, OrderState>
{
    public string Id { get; set; } = string.Empty;

    public bool IsLocked { get; set; }

    public OrderState State { get; set; } = null!;
}

// Its key has a type and a name of its own.
public sealed class NumberedOrder : IKVDocument<int, OrderState>
{
    public int Number { get; set; }

    public OrderState State { get; set; } = null!;

    int IKVDocument<int, OrderState>.Id => this.Number;
}

// Keys of any type: KVBind knows nothing about them.
public sealed class OrderDraft
{
    public int Id { get; set; }

    public string OrderId { get; set; } = string.Empty;

    public OrderState State { get; set; } = null!;
}

public partial class OrderState : KVRootNode
{
    public static KVNodeDefinition Schema { get; } = Build([]);

    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Customer")]
    public OrderCustomer Customer { get; } = new();

    [KVBind("Lines")]
    public KVCollectionNode<OrderLine> Lines { get; } = new();

    public string? CustomerName => this.Customer.Name;

    [JsonPropertyName("count")]
    public int LineCount => this.Lines.Count();

    [JsonIgnore]
    public string? Scratch { get; set; }

    // A view of a node, no data of its own.
    public OrderCustomer Buyer => this.Customer;

    public static KVNodeDefinition Build(IEnumerable<KVMigration> migrations, bool inheritCustomer = false)
    {
        var order = new KVBindBuilder<OrderState>();
        order.Field(x => x.Title, title => title.MaxLength(20));
        order.FieldGroup(x => x.Customer, customer => customer.Field(x => x.Name), options =>
        {
            if (inheritCustomer) options.Inherited();
        });
        order.Collection(x => x.Lines, lines => lines.Item<OrderLine>("LINE", line => line.Field(x => x.Amount)));
        var definition = order.Build();
        definition.Migrations.AddRange(migrations);
        return definition;
    }
}

public partial class OrderCustomer : KVFieldGroupNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }
}

public partial class OrderLine : KVCollectionItemNode
{
    [KVBind("Amount")]
    public partial decimal? Amount { get; set; }
}

// Notes would silently not be saved.
public partial class CarelessState : KVRootNode
{
    public string? Notes { get; set; }

    public string? Secret { get; private set; }

    [KVBind("Lines")]
    public KVCollectionNode<CarelessLine> Lines { get; } = new();
}

public partial class CarelessLine : KVCollectionItemNode
{
    public string? Remark { get; set; }
}
