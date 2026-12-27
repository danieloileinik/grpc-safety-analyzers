using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace GrpcSafety.Analyzers.Analysis;

internal sealed class BlockingCallDetector(GrpcSymbols symbols)
{
    // Returns the awaitable method that can replace a blocking call in an async function.
    public string? FindAlternative(GrpcCall call, CancellationToken cancellationToken)
    {
        var method = call.Invocation.TargetMethod;
        var alternative = call.IsCallInvoker ? "AsyncUnaryCall" : method.Name + "Async";
        if (
            call.IsCallInvoker
                ? method.Name is not "BlockingUnaryCall"
                : !method
                    .ContainingType.GetMembers(alternative)
                    .OfType<IMethodSymbol>()
                    .Any(candidate =>
                        GrpcSymbols.Is(candidate.ReturnType, symbols.AsyncUnaryCall)
                        && candidate.Parameters.Length == method.Parameters.Length
                    )
        )
            return null;

        var syntax = call.Invocation.Syntax;
        var enclosing = symbols
            .Compilation.GetSemanticModel(syntax.SyntaxTree)
            .GetEnclosingSymbol(syntax.SpanStart, cancellationToken);

        // A program that only waits in its entry point does not starve the thread pool.
        return
            enclosing is IMethodSymbol { IsAsync: true }
            && !SymbolEqualityComparer.Default.Equals(
                enclosing,
                symbols.Compilation.GetEntryPoint(cancellationToken)
            )
            && !syntax.Ancestors().Any(ancestor => ancestor is LockStatementSyntax)
            ? alternative
            : null;
    }
}
