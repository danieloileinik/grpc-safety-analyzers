using System;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Configuration;

internal sealed class InjectedClientResolver(GrpcSymbols symbols)
{
    private readonly INamedTypeSymbol? _endpointExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.AspNetCore.Builder.EndpointRouteBuilderExtensions"
        );
    private readonly INamedTypeSymbol? _fromServices = symbols.Compilation.GetTypeByMetadataName(
        "Microsoft.AspNetCore.Mvc.FromServicesAttribute"
    );
    private readonly LocalValueResolver _locals = symbols.Locals;
    private readonly ReadOnlyMemberResolver _members = new(symbols);

    public INamedTypeSymbol? FindClient(IOperation operation, CancellationToken cancellationToken)
    {
        operation = _locals.Resolve(operation, cancellationToken);
        if (operation is IParameterReferenceOperation parameter)
            return IsInjectedParameter(parameter.Parameter, cancellationToken)
                ? parameter.Type as INamedTypeSymbol
                : null;

        if (
            operation
            is not IMemberReferenceOperation
            {
                Member: { IsStatic: false } member,
                Type: INamedTypeSymbol client
            }
        )
            return null;

        var values = _members.FindAssignedValues(member, cancellationToken);

        return
            !values.IsEmpty
            && values.All(value => IsInjectedValue(value, client, cancellationToken))
            ? client
            : null;
    }

    private bool IsInjectedValue(
        IOperation value,
        INamedTypeSymbol client,
        CancellationToken cancellationToken
    )
    {
        return _members.SkipNullGuard(value, cancellationToken)
                is IParameterReferenceOperation source
            && IsInjectedParameter(source.Parameter, cancellationToken)
            && SymbolEqualityComparer.Default.Equals(source.Type, client);
    }

    private bool IsInjectedParameter(
        IParameterSymbol parameter,
        CancellationToken cancellationToken
    )
    {
        return parameter.Type is INamedTypeSymbol type
            && (
                GrpcSymbols.DerivesFrom(type, symbols.ClientBase)
                || symbols.CallContext is not null && type.TypeKind is TypeKind.Interface
            )
            && (
                parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor }
                || parameter
                    .GetAttributes()
                    .Any(attribute => GrpcSymbols.Is(attribute.AttributeClass, _fromServices))
                || IsEndpointParameter(parameter, cancellationToken)
            )
            && _locals.IsStable(parameter, cancellationToken);
    }

    // Minimal APIs resolve registered types from the request services.
    private bool IsEndpointParameter(
        IParameterSymbol parameter,
        CancellationToken cancellationToken
    )
    {
        if (
            _endpointExtensions is null
            || parameter
                is not {
                    ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.AnonymousFunction },
                    DeclaringSyntaxReferences.Length: 1
                }
        )
            return false;

        var lambda = parameter
            .DeclaringSyntaxReferences[0]
            .GetSyntax(cancellationToken)
            .FirstAncestorOrSelf<AnonymousFunctionExpressionSyntax>();

        return lambda
                is { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } }
            && symbols
                .Compilation.GetSemanticModel(call.SyntaxTree)
                .GetSymbolInfo(call, cancellationToken)
                .Symbol
                is IMethodSymbol method
            && method.Name.StartsWith("Map", StringComparison.Ordinal)
            && GrpcSymbols.Is(method.ContainingType, _endpointExtensions);
    }
}
