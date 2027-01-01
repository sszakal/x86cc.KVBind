using System.Collections.Generic;
using System.Text.Json.Serialization;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core.Serialization;

// What "$state" holds in JSON. Only a draft has Changes, also when they are empty: that is how it is told apart.
internal sealed class KVStoredState
{
    public KVSnapshot Snapshot { get; set; } = null!;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KVDictionary? Changes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? User { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KVSnapshot? RebaseTarget { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<KVConflict>? Conflicts { get; set; }
}
