using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core.Serialization;

// What "$state" holds in JSON. Only a draft has Changes, also when there are none: that is how it is told apart. It has
// either the snapshot it is based on or, when drafts share that, only the id of the snapshot's last commit.
internal sealed class KVStoredState
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KVSnapshot? Snapshot { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BaseCommitId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KVDictionary? Changes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? User { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KVSnapshot? RebaseTarget { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<KVConflict>? Conflicts { get; set; }
}
