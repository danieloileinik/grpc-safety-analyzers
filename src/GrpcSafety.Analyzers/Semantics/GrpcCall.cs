using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal readonly struct GrpcCall(
    IInvocationOperation invocation,
    bool isCallInvoker,
    bool isCodeFirst = false
)
{
    public IInvocationOperation Invocation { get; } = invocation;
    public bool IsCallInvoker { get; } = isCallInvoker;
    public bool IsCodeFirst { get; } = isCodeFirst;

    // A code-first method can be inherited, so the registered type is the type of the receiver.
    public INamedTypeSymbol? ClientType =>
        IsCodeFirst
            ? Invocation.Instance?.Type as INamedTypeSymbol
            : Invocation.TargetMethod.ContainingType;
}
