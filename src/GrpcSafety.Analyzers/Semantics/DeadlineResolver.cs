using System;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Analysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class DeadlineResolver(GrpcSymbols symbols, LocalValueResolver locals)
{
    private readonly ParentDeadlineResolver _parentDeadlines = new(symbols, locals);

    public DeadlineEvidence Resolve(
        GrpcCall call,
        CallArguments arguments,
        IParameterSymbol? context,
        CancellationToken cancellationToken
    )
    {
        if (arguments.Deadline is not { } argument)
            return default;

        var value = argument.Value;
        var operation = value is null ? null : locals.Resolve(value, cancellationToken);
        var date = operation is null ? null : ReadDateTimeConstructor(operation);
        if (value is not null && operation is not null)
        {
            if (
                IsLocalClock(operation, cancellationToken)
                || (
                    date is { } knownDate
                    && knownDate.Kind != DateTimeKind.Utc
                    && knownDate != DateTime.MinValue
                    && knownDate != DateTime.MaxValue
                )
            )
            {
                var expression =
                    call.Invocation.Syntax.Span.Contains(value.Syntax.Span)
                    && value.Syntax.SyntaxTree == call.Invocation.Syntax.SyntaxTree
                        ? value.Syntax
                        : arguments.Options?.Syntax ?? call.Invocation.Syntax;
                return new DeadlineEvidence(ProtectionState.Unknown, expression.GetLocation());
            }

            if (
                context is not null
                && _parentDeadlines.IsInherited(operation, context, cancellationToken)
            )
                return new DeadlineEvidence(ProtectionState.Protected);
        }

        var state = ClassifyDeadline(operation, date);
        return state is ProtectionState.Unprotected && !arguments.HasKnownAbsentPropagationToken
            ? default
            : new DeadlineEvidence(state);
    }

    internal static IOperation? Unwrap(IOperation? operation)
    {
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation { OperatorMethod: null } conversion:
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

    private static ProtectionState ClassifyDeadline(IOperation? operation, DateTime? date)
    {
        if (
            operation is null
            || operation.ConstantValue is { HasValue: true, Value: null }
            || (
                operation is IDefaultValueOperation
                && GrpcSymbols.IsNullableDateTime(operation.Type)
            )
            || operation
                is IFieldReferenceOperation
                {
                    Field:
                    { Name: "MaxValue", ContainingType.SpecialType: SpecialType.System_DateTime }
                }
        )
            return ProtectionState.Unprotected;

        if (
            operation
            is IFieldReferenceOperation
                {
                    Field:
                    { Name: "MinValue", ContainingType.SpecialType: SpecialType.System_DateTime }
                }
                or IDefaultValueOperation { Type.SpecialType: SpecialType.System_DateTime }
        )
            return ProtectionState.Protected;

        return date switch
        {
            { } value when value == DateTime.MaxValue => ProtectionState.Unprotected,
            not null => ProtectionState.Protected,
            _ => ProtectionState.Unknown,
        };
    }

    private bool IsLocalClock(IOperation operation, CancellationToken cancellationToken)
    {
        for (var depth = 0; depth <= 32; depth++)
        {
            operation = locals.Resolve(operation, cancellationToken);
            switch (operation)
            {
                case IPropertyReferenceOperation
                {
                    Property: { Name: "Now" or "Today", IsStatic: true }
                } property
                    when property.Property.ContainingType.SpecialType
                        is SpecialType.System_DateTime:
                    return true;
                case IPropertyReferenceOperation
                {
                    Property.Name: "Date",
                    Instance: { } instance
                } property
                    when property.Property.ContainingType.SpecialType
                        is SpecialType.System_DateTime:
                    operation = instance;
                    break;
                case IInvocationOperation
                {
                    Instance: { } instance,
                    TargetMethod: { } method,
                    Arguments.Length: 1
                } invocation
                    when method.ContainingType.SpecialType is SpecialType.System_DateTime
                        && method.ReturnType.SpecialType is SpecialType.System_DateTime
                        && method.Name
                            is "AddTicks"
                                or "AddMicroseconds"
                                or "AddMilliseconds"
                                or "AddSeconds"
                                or "AddMinutes"
                                or "AddHours"
                                or "AddDays"
                                or "AddMonths"
                                or "AddYears"
                        && IsKnownClockOffset(invocation.Arguments[0].Value, cancellationToken):
                    operation = instance;
                    break;
                default:
                    return false;
            }
        }

        return false;
    }

    private bool IsKnownClockOffset(IOperation operation, CancellationToken cancellationToken)
    {
        return locals.Resolve(operation, cancellationToken).ConstantValue switch
        {
            { HasValue: true, Value: int or long } => true,
            { HasValue: true, Value: double value } => !double.IsNaN(value)
                && !double.IsInfinity(value),
            _ => false,
        };
    }

    private static DateTime? ReadDateTimeConstructor(IOperation operation)
    {
        if (
            operation
                is not IObjectCreationOperation
                {
                    Type.SpecialType: SpecialType.System_DateTime,
                    Initializer: null
                } creation
            || creation.Arguments.Any(argument =>
                !argument.Value.ConstantValue.HasValue
                || argument.Parameter?.Name
                    is not (
                        "ticks"
                        or "kind"
                        or "year"
                        or "month"
                        or "day"
                        or "hour"
                        or "minute"
                        or "second"
                        or "millisecond"
                        or "microsecond"
                    )
            )
        )
            return null;

        object? Value(string name)
        {
            return creation
                .Arguments.FirstOrDefault(argument => argument.Parameter?.Name == name)
                ?.Value.ConstantValue.Value;
        }

        try
        {
            var kind = (DateTimeKind)(int)(Value("kind") ?? (int)DateTimeKind.Unspecified);
            if (Value("ticks") is long ticks)
                return new DateTime(ticks, kind);
            if (creation.Arguments.IsEmpty)
                return DateTime.MinValue;

            var microseconds = (int)(Value("microsecond") ?? 0);
            if (microseconds is < 0 or > 999)
                return null;

            return new DateTime(
                (int)Value("year")!,
                (int)Value("month")!,
                (int)Value("day")!,
                (int)(Value("hour") ?? 0),
                (int)(Value("minute") ?? 0),
                (int)(Value("second") ?? 0),
                (int)(Value("millisecond") ?? 0),
                kind
            ).AddTicks(microseconds * 10L);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
