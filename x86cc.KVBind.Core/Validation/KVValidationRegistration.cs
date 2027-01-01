using System.Collections.Generic;
using System.Reflection;

namespace x86cc.KVBind.Core;

public sealed record KVValidationRegistration(
    string ScopePath,
    bool IncludeDescendants,
    IReadOnlyList<KVCompiledValidationRule> Rules);
