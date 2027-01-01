using System;
using System.Collections.Generic;
using System.Reflection;

namespace x86cc.KVBind.Core;

public sealed record KVCompiledValidationRule(
    Func<KVValidationProfile, bool> ProfileMatches,
    Action<KVNode, string, string, List<KVValidationError>> Evaluate);
