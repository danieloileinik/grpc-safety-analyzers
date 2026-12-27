using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Analysis;

// Finds asynchronous work in a server method that could stop together with the parent RPC.
internal sealed class UnforwardedCancellationAnalyzer(GrpcSymbols symbols, GrpcCallRecognizer calls)
{
    private readonly RpcHandlerRecognizer _handlers = new(symbols);
    private readonly INamedTypeSymbol? _task = symbols.Compilation.GetTypeByMetadataName(
        "System.Threading.Tasks.Task"
    );
    private readonly INamedTypeSymbol? _genericTask = symbols.Compilation.GetTypeByMetadataName(
        "System.Threading.Tasks.Task`1"
    );
    private readonly INamedTypeSymbol? _valueTask = symbols.Compilation.GetTypeByMetadataName(
        "System.Threading.Tasks.ValueTask"
    );
    private readonly INamedTypeSymbol? _genericValueTask =
        symbols.Compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1");

    public void Analyze(OperationAnalysisContext context)
    {
        // The method that receives the context is cheap to check and excludes most calls.
        if (
            context.ContainingSymbol is not IMethodSymbol handler
            || handler.Parameters.FirstOrDefault(parameter =>
                symbols.IsParentContext(parameter.Type)
            )
                is not { } parent
            || handler.Parameters.Any(IsToken)
        )
            return;

        var invocation = (IInvocationOperation)context.Operation;
        if (
            !IsAsynchronous(invocation.TargetMethod.ReturnType)
            || IsIndependent(invocation.TargetMethod)
            || calls.TryRecognize(invocation, out _)
            || FindOmittedToken(invocation, handler.ContainingType) is not { } token
            || MayOutliveTheCall(invocation)
            || calls.IsInExpressionTree(invocation)
        )
            return;

        var properties = ImmutableDictionary<string, string?>.Empty.Add(
            DiagnosticProperties.TokenParameter,
            token
        );
        if (
            _handlers.FindStablePosition(
                parent,
                invocation.Syntax.SyntaxTree,
                context.CancellationToken
            ) is
            { } position
        )
            properties = properties.Add(
                DiagnosticProperties.ParentContextPosition,
                position.ToString(CultureInfo.InvariantCulture)
            );

        context.ReportDiagnostic(
            Diagnostic.Create(
                DiagnosticDescriptors.UnforwardedCancellation,
                invocation.Syntax.GetLocation(),
                properties,
                invocation.TargetMethod.Name
            )
        );
    }

    // Returns the name of a token parameter that the call leaves out.
    private string? FindOmittedToken(IInvocationOperation invocation, INamedTypeSymbol caller)
    {
        var method = invocation.TargetMethod;
        if (method.Parameters.FirstOrDefault(IsToken) is { } optional)
            return invocation.Arguments.Any(argument =>
                SymbolEqualityComparer.Default.Equals(argument.Parameter, optional)
                && argument.ArgumentKind is ArgumentKind.DefaultValue
            )
                ? optional.Name
                : null;
        if (method.Parameters.LastOrDefault() is { IsParams: true })
            return null;

        return method
            .ContainingType.GetMembers(method.Name)
            .OfType<IMethodSymbol>()
            .Where(candidate =>
                candidate.Arity == method.Arity
                && candidate.IsStatic == method.IsStatic
                && candidate.Parameters.Length == method.Parameters.Length + 1
                && IsToken(candidate.Parameters.Last())
                && symbols.Compilation.IsSymbolAccessibleWithin(candidate, caller)
            )
            .Select(candidate =>
                candidate.Arity == 0 ? candidate : candidate.Construct([.. method.TypeArguments])
            )
            .FirstOrDefault(candidate =>
                SymbolEqualityComparer.Default.Equals(candidate.ReturnType, method.ReturnType)
                && candidate
                    .Parameters.Take(method.Parameters.Length)
                    .Zip(
                        method.Parameters,
                        (left, right) =>
                            left.RefKind == right.RefKind
                            && SymbolEqualityComparer.Default.Equals(left.Type, right.Type)
                    )
                    .All(isSame => isSame)
            )
            ?.Parameters.Last()
            .Name;
    }

    // Cleanup, background work and functions with their own token are meant to ignore the caller.
    private bool MayOutliveTheCall(IOperation operation)
    {
        for (var current = operation; current.Parent is { } parent; current = parent)
            switch (parent)
            {
                case ICatchClauseOperation:
                case ITryOperation statement when ReferenceEquals(statement.Finally, current):
                case IAnonymousFunctionOperation lambda
                    when lambda.Symbol.Parameters.Any(IsToken) || StartsBackgroundWork(lambda):
                case ILocalFunctionOperation local when local.Symbol.Parameters.Any(IsToken):
                    return true;
            }

        return false;
    }

    private static bool StartsBackgroundWork(IAnonymousFunctionOperation lambda)
    {
        IOperation? current = lambda.Parent;
        while (current is IDelegateCreationOperation or IConversionOperation)
            current = current.Parent;

        return current is IArgumentOperation { Parent: IInvocationOperation starter }
            && starter.TargetMethod.Name
                is "Run"
                    or "StartNew"
                    or "QueueUserWorkItem"
                    or "UnsafeQueueUserWorkItem";
    }

    private bool IsToken(IParameterSymbol parameter) =>
        GrpcSymbols.Is(parameter.Type, symbols.CancellationToken);

    private bool IsAsynchronous(ITypeSymbol type) =>
        GrpcSymbols.Is(type, _task)
        || GrpcSymbols.Is(type, _genericTask)
        || GrpcSymbols.Is(type, _valueTask)
        || GrpcSymbols.Is(type, _genericValueTask)
        || GrpcSymbols.Is(type, symbols.AsyncEnumerable);

    // gRPC streams already follow the parent call, and Task.Run starts background work.
    private bool IsIndependent(IMethodSymbol method) =>
        method.ContainingNamespace.ToDisplayString()
            is "Grpc.Core"
                or "ProtoBuf.Grpc"
                or "ProtoBuf.Grpc.Client"
        || method.Name is "Run" && GrpcSymbols.Is(method.ContainingType, _task);
}
