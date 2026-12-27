using System.Threading;
using Microsoft.CodeAnalysis;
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

        if (
            operation
                is IPropertyReferenceOperation
                {
                    Property.Name: "Deadline",
                    Instance: { } receiver
                } property
            && GrpcSymbols.Is(property.Property.ContainingType, symbols.ServerCallContext)
            && locals.Resolve(receiver, cancellationToken) is IParameterReferenceOperation parameter
            && SymbolEqualityComparer.Default.Equals(parameter.Parameter, context)
            && locals.IsStable(context, cancellationToken)
        )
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
