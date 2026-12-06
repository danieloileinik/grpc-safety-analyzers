using System.Threading;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class CancellationTokenResolver(GrpcSymbols symbols, LocalValueResolver locals)
{
    public bool IsDefinitelyMissing(CallArguments arguments, CancellationToken cancellationToken)
    {
        if (
            !arguments.HasKnownAbsentPropagationToken
            || arguments.CancellationToken is not { } argument
        )
            return false;

        if (argument.Value is null)
            return true;
        var value = locals.Resolve(argument.Value, cancellationToken);
        if (!GrpcSymbols.Is(value.Type, symbols.CancellationToken))
            return false;

        return value
                is IDefaultValueOperation
                    or IPropertyReferenceOperation { Property: { Name: "None", IsStatic: true } }
                    or IObjectCreationOperation { Arguments.IsEmpty: true }
            || (
                value is IObjectCreationOperation { Arguments.Length: 1 } creation
                && creation.Arguments[0].Value.ConstantValue is { HasValue: true, Value: false }
            );
    }
}
