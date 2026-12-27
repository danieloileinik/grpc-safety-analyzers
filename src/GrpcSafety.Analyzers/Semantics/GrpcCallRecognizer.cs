using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class GrpcCallRecognizer(GrpcSymbols symbols)
{
    public bool TryRecognize(IInvocationOperation invocation, out GrpcCall call)
    {
        var method = invocation.TargetMethod;
        var isCallInvoker = IsCallInvokerMethod(method);

        var isGeneratedClientCall =
            GrpcSymbols.DerivesFrom(method.ContainingType, symbols.ClientBase)
            && IsGenerated(method)
            && method.Parameters.Any(parameter =>
                GrpcSymbols.Is(parameter.Type, symbols.CallOptions)
                || (parameter.Name is "deadline" && GrpcSymbols.IsNullableDateTime(parameter.Type))
            );

        // Any interface can be a code-first contract. The origin of the client decides later.
        var isCodeFirstCall =
            symbols.CallContext is not null
            && method.ContainingType.TypeKind is TypeKind.Interface
            && method.Parameters.Any(parameter =>
                GrpcSymbols.Is(parameter.Type, symbols.CallContext)
            );

        call = new GrpcCall(invocation, isCallInvoker, isCodeFirstCall);
        return isCallInvoker || isGeneratedClientCall || isCodeFirstCall;
    }

    // Expression trees, such as mock setups, describe calls without running them.
    public bool IsInExpressionTree(IOperation operation)
    {
        for (var current = operation; current is not null; current = current.Parent)
            if (
                current is IConversionOperation { Operand: IAnonymousFunctionOperation } conversion
                && GrpcSymbols.Is(conversion.Type, symbols.Expression)
            )
                return true;

        return false;
    }

    private bool IsCallInvokerMethod(IMethodSymbol method)
    {
        method = method.OriginalDefinition;
        while (method.OverriddenMethod is { } overriddenMethod)
            method = overriddenMethod;

        return GrpcSymbols.Is(method.ContainingType, symbols.CallInvoker)
            && method.Name
                is "AsyncUnaryCall"
                    or "BlockingUnaryCall"
                    or "AsyncServerStreamingCall"
                    or "AsyncClientStreamingCall"
                    or "AsyncDuplexStreamingCall";
    }

    private bool IsGenerated(ISymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
            if (symbols.HasGeneratorAttribute(current))
                return true;

        return false;
    }
}
