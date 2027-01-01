using System.Collections.Generic;
using System.Reflection;

namespace x86cc.KVBind.Core;

// TValue ties a factory to the value type of the field it builds rules for, at compile time.
#pragma warning disable S2326
internal interface IKVFieldValidationRuleFactory<TValue>
{
    IReadOnlyList<KVCompiledValidationRule> Build();
}

#pragma warning restore S2326

internal interface IKVCollectionValidationRuleFactory
{
    IReadOnlyList<KVCompiledValidationRule> Build();
}
