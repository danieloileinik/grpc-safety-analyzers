using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class ParentDeadlineResolver(
    GrpcSymbols symbols,
    LocalValueResolver locals,
    TimeExpressionResolver time
)
{
    public bool IsInherited(
        IOperation operation,
        IParameterSymbol context,
        CancellationToken cancellationToken,
        int depth = 0
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > 32)
            return false;
        operation = locals.Resolve(operation, cancellationToken);

        if (IsParentDeadline(operation, context, cancellationToken))
            return true;

        if (time.TryGetShift(operation, cancellationToken, out var origin, out var sign))
            return sign <= 0 && IsInherited(origin, context, cancellationToken, depth + 1);

        if (
            operation
                is not IConditionalOperation
                {
                    Condition: IBinaryOperation { IsLifted: false } comparison,
                    WhenFalse: { } whenFalse
                } conditional
            || comparison.OperatorMethod?.ContainingType.SpecialType
                is not SpecialType.System_DateTime
        )
            return false;
        var ascending =
            comparison.OperatorKind
            is BinaryOperatorKind.LessThan
                or BinaryOperatorKind.LessThanOrEqual;
        var descending =
            comparison.OperatorKind
            is BinaryOperatorKind.GreaterThan
                or BinaryOperatorKind.GreaterThanOrEqual;
        if (!ascending && !descending)
            return false;
        var minimum = ascending ? comparison.LeftOperand : comparison.RightOperand;
        var maximum = ascending ? comparison.RightOperand : comparison.LeftOperand;
        return SameStableValue(minimum, conditional.WhenTrue, context, cancellationToken)
            && SameStableValue(maximum, whenFalse, context, cancellationToken)
            && (
                IsInherited(comparison.LeftOperand, context, cancellationToken, depth + 1)
                || IsInherited(comparison.RightOperand, context, cancellationToken, depth + 1)
            );
    }

    // A parent without a deadline reports DateTime.MaxValue, which cannot be shifted safely.
    public bool IsUnguardedShift(
        IOperation operation,
        IParameterSymbol context,
        CancellationToken cancellationToken
    )
    {
        var shifted = false;
        for (var depth = 0; depth <= 32; depth++)
        {
            operation = locals.Resolve(operation, cancellationToken);
            if (!time.TryGetShift(operation, cancellationToken, out var origin, out var sign))
                break;

            shifted |= sign is not 0;
            operation = origin;
        }

        return shifted
            && IsParentDeadline(operation, context, cancellationToken)
            && !context.ContainingSymbol.DeclaringSyntaxReferences.Any(reference =>
                reference
                    .GetSyntax(cancellationToken)
                    .DescendantNodes()
                    .OfType<IdentifierNameSyntax>()
                    .Any(name => name.Identifier.ValueText is "MaxValue")
            );
    }

    private bool IsParentDeadline(
        IOperation operation,
        IParameterSymbol context,
        CancellationToken cancellationToken
    ) =>
        operation
            is IPropertyReferenceOperation
            {
                Property.Name: "Deadline",
                Instance: { } receiver
            } property
        && (
            symbols.IsParentContext(property.Property.ContainingType)
            || GrpcSymbols.Is(property.Property.ContainingType, symbols.CallOptions)
        )
        && SkipContextWrapper(locals.Resolve(receiver, cancellationToken), cancellationToken)
            is IParameterReferenceOperation parameter
        && SymbolEqualityComparer.Default.Equals(parameter.Parameter, context)
        && locals.IsStable(context, cancellationToken);

    // A code-first context exposes the same deadline through its options and server context.
    private IOperation SkipContextWrapper(
        IOperation receiver,
        CancellationToken cancellationToken
    ) =>
        receiver
            is IPropertyReferenceOperation
            {
                Property.Name: "CallOptions" or "ServerCallContext",
                Instance: { } context
            } wrapper
        && GrpcSymbols.Is(wrapper.Property.ContainingType, symbols.CallContext)
            ? locals.Resolve(context, cancellationToken)
            : receiver;

    private bool SameStableValue(
        IOperation first,
        IOperation second,
        IParameterSymbol context,
        CancellationToken cancellationToken
    )
    {
        first = LocalValueResolver.Unwrap(first)!;
        second = LocalValueResolver.Unwrap(second)!;
        if (
            first is ILocalReferenceOperation leftLocal
            && second is ILocalReferenceOperation rightLocal
        )
            return SymbolEqualityComparer.Default.Equals(leftLocal.Local, rightLocal.Local)
                && locals.IsStable(leftLocal.Local, cancellationToken);

        if (
            first is IParameterReferenceOperation leftParameter
            && second is IParameterReferenceOperation rightParameter
        )
            return SymbolEqualityComparer.Default.Equals(
                    leftParameter.Parameter,
                    rightParameter.Parameter
                ) && locals.IsStable(leftParameter.Parameter, cancellationToken);

        if (first.ConstantValue.HasValue && second.ConstantValue.HasValue)
            return Equals(first.ConstantValue.Value, second.ConstantValue.Value)
                && SymbolEqualityComparer.Default.Equals(first.Type, second.Type);

        return IsParentProperty(first, context, cancellationToken)
            && IsParentProperty(second, context, cancellationToken);
    }

    private bool IsParentProperty(
        IOperation operation,
        IParameterSymbol context,
        CancellationToken cancellationToken
    )
    {
        return operation is IPropertyReferenceOperation { Property.Name: "Deadline" }
            && IsInherited(operation, context, cancellationToken);
    }
}
