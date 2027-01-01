using System.Reflection;

namespace x86cc.KVBind.Core;

public sealed record KVCollectionAggregateRule(string FieldKey, decimal Threshold, KVCollectionAggregateComparison Comparison, string ErrorCode);
