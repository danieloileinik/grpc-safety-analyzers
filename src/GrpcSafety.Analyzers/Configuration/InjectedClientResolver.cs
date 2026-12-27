using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Configuration;

internal sealed class InjectedClientResolver(GrpcSymbols symbols)
{
    private readonly LocalValueResolver _locals = symbols.Locals;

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
                Member: { IsStatic: false, DeclaringSyntaxReferences.Length: 1 } member,
                Type: INamedTypeSymbol client
            }
        )
            return null;

        var source = member.DeclaringSyntaxReferences[0];
        if (
            !symbols.Compilation.ContainsSyntaxTree(source.SyntaxTree)
            || !IsAssignedOnlyDuringConstruction(
                member,
                source.GetSyntax(cancellationToken),
                out var initializer
            )
        )
            return null;

        var assigned = false;
        if (initializer is not null)
        {
            var model = symbols.Compilation.GetSemanticModel(initializer.SyntaxTree);
            if (
                model.GetOperation(initializer, cancellationToken) is not { } value
                || !IsInjectedValue(value, client, cancellationToken)
            )
                return null;

            assigned = true;
        }

        foreach (var constructor in member.ContainingType.InstanceConstructors)
        foreach (var reference in constructor.DeclaringSyntaxReferences)
        {
            var declaration = reference.GetSyntax(cancellationToken);
            var model = symbols.Compilation.GetSemanticModel(declaration.SyntaxTree);
            foreach (
                var assignment in declaration.DescendantNodes().OfType<AssignmentExpressionSyntax>()
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (
                    model.GetOperation(assignment, cancellationToken)
                    is not IAssignmentOperation write
                )
                    continue;
                if (write.Target is IMemberReferenceOperation target)
                {
                    if (!SymbolEqualityComparer.Default.Equals(target.Member, member))
                        continue;
                    if (
                        write is not ISimpleAssignmentOperation
                        || !IsInjectedValue(write.Value, client, cancellationToken)
                    )
                        return null;

                    assigned = true;
                }
                else if (
                    write is IDeconstructionAssignmentOperation
                    && write
                        .Target.DescendantsAndSelf()
                        .OfType<IMemberReferenceOperation>()
                        .Any(item => SymbolEqualityComparer.Default.Equals(item.Member, member))
                )
                {
                    return null;
                }
            }
        }

        return assigned ? client : null;
    }

    private static bool IsAssignedOnlyDuringConstruction(
        ISymbol member,
        SyntaxNode declaration,
        out ExpressionSyntax? initializer
    )
    {
        (var supported, initializer) = (member, declaration) switch
        {
            (IFieldSymbol { IsReadOnly: true }, VariableDeclaratorSyntax field) => (
                true,
                field.Initializer?.Value
            ),
            // An override could return another client, so only plain get-only auto-properties qualify.
            (
                IPropertySymbol
                {
                    IsReadOnly: true,
                    IsVirtual: false,
                    IsOverride: false,
                    IsAbstract: false
                },
                PropertyDeclarationSyntax { AccessorList: { } accessors } property
            )
                when accessors.Accessors.All(accessor =>
                    accessor is { Body: null, ExpressionBody: null }
                ) => (true, property.Initializer?.Value),
            _ => (false, null),
        };

        return supported;
    }

    private bool IsInjectedValue(
        IOperation value,
        INamedTypeSymbol client,
        CancellationToken cancellationToken
    )
    {
        var origin = _locals.Resolve(value, cancellationToken);
        // A throwing null guard still stores the injected instance.
        if (
            origin is ICoalesceOperation guard
            && LocalValueResolver.Unwrap(guard.WhenNull) is IThrowOperation
        )
            origin = _locals.Resolve(guard.Value, cancellationToken);

        return origin is IParameterReferenceOperation source
            && IsInjectedParameter(source.Parameter, cancellationToken)
            && SymbolEqualityComparer.Default.Equals(source.Type, client);
    }

    private bool IsInjectedParameter(
        IParameterSymbol parameter,
        CancellationToken cancellationToken
    )
    {
        return parameter
                is {
                    ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor },
                    Type: INamedTypeSymbol type
                }
            && GrpcSymbols.DerivesFrom(type, symbols.ClientBase)
            && _locals.IsStable(parameter, cancellationToken);
    }
}
