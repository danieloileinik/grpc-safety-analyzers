using System;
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

    public IParameterSymbol? FindContext(ISymbol? enclosing, CancellationToken cancellationToken)
    {
        for (var current = enclosing; current is not null; current = current.ContainingSymbol)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current is not IMethodSymbol { IsOverride: true } method)
                continue;

            var context = method.Parameters.FirstOrDefault(parameter =>
                GrpcSymbols.Is(parameter.Type, symbols.ServerCallContext)
            );
            if (context is null)
                continue;

            for (
                var overridden = method.OverriddenMethod;
                overridden is not null;
                overridden = overridden.OverriddenMethod
            )
                if (
                    overridden.ContainingType.Name.EndsWith("Base", StringComparison.Ordinal)
                    && (
                        symbols.HasGeneratorAttribute(overridden)
                        || symbols.HasGeneratorAttribute(overridden.ContainingType)
                    )
                    && overridden.Parameters.Length > context.Ordinal
                    && GrpcSymbols.Is(
                        overridden.Parameters[context.Ordinal].Type,
                        symbols.ServerCallContext
                    )
                )
                    return context;
        }

        return null;
    }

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
