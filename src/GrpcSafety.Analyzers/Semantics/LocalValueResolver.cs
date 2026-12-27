using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class LocalValueResolver(Compilation compilation)
{
    private readonly ConcurrentDictionary<ISymbol, bool> _stableSymbols = new(
        SymbolEqualityComparer.Default
    );

    internal static IOperation? Unwrap(IOperation? operation)
    {
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation { OperatorMethod: null } conversion:
                    // Narrowing or unsigned casts can change the value or even reverse its sign.
                    if (
                        conversion.Conversion.IsNumeric
                        && (!conversion.Conversion.IsImplicit || conversion.ConstantValue.HasValue)
                    )
                        return conversion;
                    operation = conversion.Operand;
                    break;
                case IParenthesizedOperation parenthesized:
                    operation = parenthesized.Operand;
                    break;
                default:
                    return operation;
            }
        }
    }

    public IOperation Resolve(
        IOperation operation,
        CancellationToken cancellationToken,
        Func<ILocalSymbol, CancellationToken, bool>? mayFollow = null
    )
    {
        operation = Unwrap(operation)!;
        if (operation is not (ILocalReferenceOperation or IMemberReferenceOperation))
            return operation;

        HashSet<ISymbol> visited = [with(SymbolEqualityComparer.Default)];
        while (visited.Count < 32)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation is IMemberReferenceOperation { Member: var member })
            {
                // A readonly reference can still expose mutable state, so only plain values are followed.
                if (
                    operation.Type
                        is not ({ IsValueType: true } or { SpecialType: SpecialType.System_String })
                    || !visited.Add(member)
                    || ReadStaticInitializer(member, cancellationToken) is not { } initial
                )
                    break;

                operation = initial;
                continue;
            }

            if (operation is not ILocalReferenceOperation reference)
                break;
            if (
                !visited.Add(reference.Local)
                || !IsStable(reference.Local, cancellationToken)
                || (mayFollow is not null && !mayFollow(reference.Local, cancellationToken))
                || reference.Local.DeclaringSyntaxReferences.Length != 1
                || reference.Local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken)
                    is not VariableDeclaratorSyntax { Initializer.Value: { } initializer }
            )
                break;

            var model = compilation.GetSemanticModel(initializer.SyntaxTree);
            var value = model.GetOperation(initializer, cancellationToken);
            if (value is null)
                break;
            operation = Unwrap(value)!;
        }

        return operation;
    }

    // Returns the only value a static readonly member can hold.
    public IOperation? ReadStaticInitializer(ISymbol member, CancellationToken cancellationToken)
    {
        if (
            member
                is not (
                    IFieldSymbol { IsStatic: true, IsReadOnly: true }
                    or IPropertySymbol { IsStatic: true, IsReadOnly: true }
                )
            || member.DeclaringSyntaxReferences.Length != 1
            || member.ContainingType.StaticConstructors.Any(constructor =>
                !constructor.DeclaringSyntaxReferences.IsEmpty
            )
        )
            return null;

        var declaration = member.DeclaringSyntaxReferences[0];
        if (!compilation.ContainsSyntaxTree(declaration.SyntaxTree))
            return null;

        var initializer = declaration.GetSyntax(cancellationToken) switch
        {
            VariableDeclaratorSyntax field => field.Initializer?.Value,
            PropertyDeclarationSyntax property => property.Initializer?.Value,
            _ => null,
        };

        return initializer is null
            ? null
            : Unwrap(
                compilation
                    .GetSemanticModel(initializer.SyntaxTree)
                    .GetOperation(initializer, cancellationToken)
            );
    }

    public IAnonymousFunctionOperation? ResolveLambda(
        IOperation operation,
        CancellationToken cancellationToken
    )
    {
        var value = Resolve(operation, cancellationToken);
        return (value is IDelegateCreationOperation creation ? creation.Target : value)
            as IAnonymousFunctionOperation;
    }

    public bool IsStable(ISymbol symbol, CancellationToken cancellationToken)
    {
        return _stableSymbols.GetOrAdd(
            symbol,
            candidate => IsUnmodified(candidate, cancellationToken)
        );
    }

    private bool IsUnmodified(ISymbol symbol, CancellationToken cancellationToken)
    {
        if (
            symbol is ILocalSymbol { RefKind: not RefKind.None }
            || symbol.DeclaringSyntaxReferences.Length != 1
        )
            return false;

        var declaration = symbol.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        if (
            symbol
                is IParameterSymbol
                {
                    ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor } ctor
                }
            && declaration.Parent?.Parent is TypeDeclarationSyntax
        )
        {
            // Primary constructor parameters may be captured by any part of the type.
            return ctor.ContainingType.DeclaringSyntaxReferences.All(part =>
                IsUnmodifiedIn(symbol, part.GetSyntax(cancellationToken), cancellationToken)
            );
        }

        var root =
            declaration.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault()
            ?? declaration.SyntaxTree.GetRoot(cancellationToken);
        return IsUnmodifiedIn(symbol, root, cancellationToken);
    }

    private bool IsUnmodifiedIn(
        ISymbol symbol,
        SyntaxNode root,
        CancellationToken cancellationToken
    )
    {
        var model = compilation.GetSemanticModel(root.SyntaxTree);
        foreach (var identifier in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                identifier.Identifier.ValueText != symbol.Name
                || !SymbolEqualityComparer.Default.Equals(
                    model.GetSymbolInfo(identifier, cancellationToken).Symbol,
                    symbol
                )
            )
                continue;

            var reference = model.GetOperation(identifier, cancellationToken);
            if (
                identifier.Parent is ArgumentSyntax { RefKindKeyword.RawKind: not 0 }
                || identifier.Ancestors().Any(ancestor => ancestor is RefExpressionSyntax)
            )
                return false;
            for (var current = reference; current?.Parent is { } parent; current = parent)
            {
                if (
                    (
                        parent is IAssignmentOperation assignment
                        && ReferenceEquals(current, assignment.Target)
                    )
                    || parent is IIncrementOrDecrementOperation
                    || parent is IArgumentOperation { Parameter.RefKind: not RefKind.None }
                    || parent is IAddressOfOperation
                )
                    return false;

                if (
                    parent
                    is not (ITupleOperation or IConversionOperation or IParenthesizedOperation)
                )
                    break;
            }
        }

        return true;
    }
}
