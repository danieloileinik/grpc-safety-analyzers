using System.Collections.Generic;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Configuration;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Analysis;

// Finds handlers of OperationCanceledException around code that only gRPC can cancel.
internal sealed class CancellationHandlerAnalyzer(
    GrpcSymbols symbols,
    GrpcCallRecognizer calls,
    IClientConfigurationResolver configurations
)
{
    private readonly INamedTypeSymbol? _operationCanceled =
        symbols.Compilation.GetTypeByMetadataName("System.OperationCanceledException");
    private readonly INamedTypeSymbol? _rpcException = symbols.Compilation.GetTypeByMetadataName(
        "Grpc.Core.RpcException"
    );

    public void Analyze(OperationAnalysisContext context)
    {
        var statement = (ITryOperation)context.Operation;
        var handler = statement.Catches.FirstOrDefault(item => IsCancellation(item.ExceptionType));
        if (
            handler?.Syntax is not CatchClauseSyntax { Declaration: { } declaration }
            || statement.Catches.Any(item => GrpcSymbols.Is(item.ExceptionType, _rpcException))
        )
            return;

        var hasCall = false;
        foreach (var operation in FindExecuted(statement.Body))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            switch (Classify(operation, context.CancellationToken))
            {
                case true:
                    hasCall = true;
                    break;
                case false:
                    return;
            }
        }

        if (hasCall)
            context.ReportDiagnostic(
                Diagnostic.Create(
                    DiagnosticDescriptors.UnreachableCancellationHandler,
                    declaration.Type.GetLocation()
                )
            );
    }

    // True means a gRPC operation and false means another source of cancellation.
    private bool? Classify(IOperation operation, CancellationToken cancellationToken)
    {
        switch (operation)
        {
            case ITryOperation:
            case IThrowOperation { Exception: { } exception }
                when IsCancellation(LocalValueResolver.Unwrap(exception)?.Type):
                return false;
            case IInvocationOperation invocation
                when calls.TryRecognize(invocation, out var call) && !call.IsCodeFirst:
                return ThrowsRpcException(call, cancellationToken);
            case IInvocationOperation invocation:
                if (FindCallObject(invocation) is { } source)
                    return IsKnownCall(source, cancellationToken) ? true : false;

                return
                    invocation.TargetMethod.Name is "ThrowIfCancellationRequested"
                    || invocation.Arguments.Any(argument =>
                        GrpcSymbols.Is(argument.Parameter?.Type, symbols.CancellationToken)
                        && argument.ArgumentKind is not ArgumentKind.DefaultValue
                    )
                    ? false
                    : null;
            case IAwaitOperation awaited:
                return
                    FindCallObject(awaited.Operation) is { } task
                    && IsKnownCall(task, cancellationToken)
                    ? true
                    : false;
            case IForEachLoopOperation { IsAsynchronous: true } loop:
                return
                    FindCallObject(loop.Collection) is { } stream
                    && IsKnownCall(stream, cancellationToken)
                    ? true
                    : false;
            default:
                return null;
        }
    }

    // Finds the call behind call.ResponseAsync or call.ResponseStream.ReadAllAsync(token).
    private IOperation? FindCallObject(IOperation operation)
    {
        var current = LocalValueResolver.Unwrap(operation);
        while (current is not null)
        {
            if (symbols.IsCallObject(current.Type))
                return current;

            current = LocalValueResolver.Unwrap(
                current switch
                {
                    IPropertyReferenceOperation property => property.Instance,
                    IInvocationOperation invocation when KeepsException(invocation.TargetMethod) =>
                        invocation.Instance ?? invocation.Arguments.FirstOrDefault()?.Value,
                    _ => null,
                }
            );
        }

        return null;
    }

    // Other wrappers, such as Task.WaitAsync, can throw OperationCanceledException themselves.
    private static bool KeepsException(IMethodSymbol method) =>
        method.Name is "ConfigureAwait" or "WithCancellation"
        || method.ContainingNamespace.ToDisplayString() is "Grpc.Core";

    private bool IsKnownCall(IOperation source, CancellationToken cancellationToken) =>
        symbols.Locals.Resolve(source, cancellationToken) is IInvocationOperation invocation
        && calls.TryRecognize(invocation, out var call)
        && ThrowsRpcException(call, cancellationToken);

    // An interceptor can replace the exception.
    private bool ThrowsRpcException(GrpcCall call, CancellationToken cancellationToken) =>
        configurations.Resolve(call, cancellationToken)
            is { Interceptors.IsEmpty: true, Channel.MayThrowOperationCanceled: false };

    private bool IsCancellation(ITypeSymbol? type) =>
        GrpcSymbols.DerivesFrom(type as INamedTypeSymbol, _operationCanceled);

    // Nested functions may run after the statement has finished.
    private static IEnumerable<IOperation> FindExecuted(IOperation root)
    {
        foreach (var child in root.ChildOperations)
        {
            if (child is IAnonymousFunctionOperation or ILocalFunctionOperation)
                continue;

            yield return child;
            foreach (var nested in FindExecuted(child))
                yield return nested;
        }
    }
}
