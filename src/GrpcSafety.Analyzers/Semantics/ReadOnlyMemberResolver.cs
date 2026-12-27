using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class ReadOnlyMemberResolver(GrpcSymbols symbols)
{
    private readonly LocalValueResolver _locals = symbols.Locals;

    // Follows members that can only hold one created value. Injected values keep their member.
    public IOperation Follow(IOperation operation, CancellationToken cancellationToken)
    {
        operation = _locals.Resolve(operation, cancellationToken);
        for (var depth = 0; depth <= 32; depth++)
        {
            if (operation is not IMemberReferenceOperation { Member: var member })
                break;

            var values = FindAssignedValues(member, cancellationToken);
            if (values.Length != 1)
                break;

            var origin = SkipNullGuard(values[0], cancellationToken);
            if (
                origin
                is not (
                    IObjectCreationOperation
                    or IInvocationOperation
                    or IMemberReferenceOperation
                )
            )
                break;

            operation = origin;
        }

        return operation;
    }

    // A throwing null guard still stores the guarded value.
    public IOperation SkipNullGuard(IOperation value, CancellationToken cancellationToken)
    {
        var origin = _locals.Resolve(value, cancellationToken);

        return
            origin is ICoalesceOperation guard
            && LocalValueResolver.Unwrap(guard.WhenNull) is IThrowOperation
            ? _locals.Resolve(guard.Value, cancellationToken)
            : origin;
    }

    // Returns every value stored during construction, or nothing when other writes are possible.
    public ImmutableArray<IOperation> FindAssignedValues(
        ISymbol member,
        CancellationToken cancellationToken
    )
    {
        if (member.DeclaringSyntaxReferences.Length != 1)
            return [];

        var source = member.DeclaringSyntaxReferences[0];
        if (
            !symbols.Compilation.ContainsSyntaxTree(source.SyntaxTree)
            || !IsAssignedOnlyDuringConstruction(
                member,
                source.GetSyntax(cancellationToken),
                out var initializer
            )
        )
            return [];

        var values = ImmutableArray.CreateBuilder<IOperation>();
        if (initializer is not null)
        {
            var model = symbols.Compilation.GetSemanticModel(initializer.SyntaxTree);
            if (model.GetOperation(initializer, cancellationToken) is not { } value)
                return [];

            values.Add(value);
        }

        var constructors = member.IsStatic
            ? member.ContainingType.StaticConstructors
            : member.ContainingType.InstanceConstructors;
        foreach (var reference in constructors.SelectMany(item => item.DeclaringSyntaxReferences))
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
                    || !write
                        .Target.DescendantsAndSelf()
                        .OfType<IMemberReferenceOperation>()
                        .Any(item => SymbolEqualityComparer.Default.Equals(item.Member, member))
                )
                    continue;
                if (
                    write is ISimpleAssignmentOperation { Target: IMemberReferenceOperation target }
                )
                {
                    if (SymbolEqualityComparer.Default.Equals(target.Member, member))
                        values.Add(write.Value);
                }
                else
                {
                    return [];
                }
            }
        }

        return values.ToImmutable();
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
}
