using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class RpcHandlerRecognizer(GrpcSymbols symbols)
{
    private readonly INamedTypeSymbol? _backgroundService =
        symbols.Compilation.GetTypeByMetadataName("Microsoft.Extensions.Hosting.BackgroundService");
    private readonly INamedTypeSymbol? _hostedService = symbols.Compilation.GetTypeByMetadataName(
        "Microsoft.Extensions.Hosting.IHostedService"
    );

    public ISymbol? FindEnclosingSymbol(GrpcCall call, CancellationToken cancellationToken)
    {
        var model = symbols.Compilation.GetSemanticModel(call.Invocation.Syntax.SyntaxTree);
        return model.GetEnclosingSymbol(call.Invocation.Syntax.SpanStart, cancellationToken);
    }

    // Helpers and interceptors that receive the parent context can forward it like a handler.
    public IParameterSymbol? FindContext(ISymbol? enclosing, CancellationToken cancellationToken)
    {
        for (var current = enclosing; current is not null; current = current.ContainingSymbol)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                current is IMethodSymbol method
                && method.Parameters.FirstOrDefault(parameter =>
                    symbols.IsParentContext(parameter.Type)
                )
                    is { } context
            )
                return context;
        }

        return null;
    }

    // A code fix can use the context only when no other value replaces it.
    public int? FindStablePosition(
        IParameterSymbol context,
        SyntaxTree tree,
        CancellationToken cancellationToken
    ) =>
        symbols.Locals.IsStable(context, cancellationToken)
            ? context
                .Locations.FirstOrDefault(location => location.SourceTree == tree)
                ?.SourceSpan.Start
            : null;

    public bool IsHostedServiceEntryPoint(ISymbol? enclosing)
    {
        if (enclosing is not IMethodSymbol method)
            return false;
        for (
            var overridden = method.OverriddenMethod;
            overridden is not null;
            overridden = overridden.OverriddenMethod
        )
            if (
                overridden.Name is "ExecuteAsync"
                && GrpcSymbols.Is(overridden.ContainingType, _backgroundService)
            )
                return true;

        return _hostedService is not null
            && _hostedService
                .GetMembers()
                .OfType<IMethodSymbol>()
                .Any(member =>
                    SymbolEqualityComparer.Default.Equals(
                        method.ContainingType.FindImplementationForInterfaceMember(member),
                        method
                    )
                );
    }
}
