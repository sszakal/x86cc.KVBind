using System;
using System.Linq.Expressions;
using System.Reflection;

namespace x86cc.KVBind.Core;

// Reads which method a registration names, as in x => x.UpdateTotal.
internal static class KVMethodSelector
{
    public static MethodInfo MethodOf(LambdaExpression selector, string registration)
    {
        ArgumentNullException.ThrowIfNull(selector);

        // The compiler turns the method group into a call that creates the delegate, possibly converted.
        var body = selector.Body is UnaryExpression { NodeType: ExpressionType.Convert } conversion ? conversion.Operand : selector.Body;
        return body is MethodCallExpression { Object: ConstantExpression { Value: MethodInfo method } }
            ? method
            : throw new InvalidOperationException($"{registration} registration must select an instance method group, for example x => x.Recalculate.");
    }
}
