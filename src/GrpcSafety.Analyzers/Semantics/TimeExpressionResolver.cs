using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class TimeExpressionResolver(GrpcSymbols symbols)
{
    // A null sign means that the offset is a runtime value.
    public bool TryGetShift(
        IOperation expression,
        CancellationToken cancellationToken,
        out IOperation origin,
        out int? sign
    )
    {
        double? amount;
        switch (expression)
        {
            case IBinaryOperation
            {
                OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract,
                OperatorMethod.ContainingType: { } type
            } binary when IsDate(type) && IsDate(binary.Type):
                origin = binary.LeftOperand;
                amount = DurationTicks(binary.RightOperand, cancellationToken);
                if (binary.OperatorKind == BinaryOperatorKind.Subtract)
                    amount = -amount;
                break;
            case IInvocationOperation
            {
                Instance: { } instance,
                Arguments.Length: 1,
                TargetMethod: { Name: var name } method
            } call when IsDate(method.ContainingType) && IsDate(call.Type) && IsShift(name):
                origin = instance;
                var argument = call.Arguments[0].Value;
                amount = name switch
                {
                    "Add" => DurationTicks(argument, cancellationToken),
                    "Subtract" => -DurationTicks(argument, cancellationToken),
                    _ => Number(argument, cancellationToken),
                };
                break;
            default:
                origin = expression;
                sign = null;
                return false;
        }

        sign = amount is { } known ? Math.Sign(known) : null;
        return true;
    }

    // Finds the clock behind a relative time, for example UtcNow in UtcNow.AddSeconds(5).
    // Offsets known only at runtime can compensate for an old clock value.
    public IOperation? FindClock(
        IOperation operation,
        CancellationToken cancellationToken,
        out ImmutableArray<SyntaxNode> runtimeOffsets
    )
    {
        runtimeOffsets = [];
        for (var depth = 0; depth <= 32; depth++)
        {
            operation = symbols.Locals.Resolve(operation, cancellationToken);
            if (TryGetShift(operation, cancellationToken, out var origin, out var sign))
            {
                if (sign is null)
                    runtimeOffsets = runtimeOffsets.Add(operation.Syntax);
                operation = origin;
                continue;
            }

            switch (operation)
            {
                case IPropertyReferenceOperation
                {
                    Property: { IsStatic: true, Name: "Now" or "Today" or "UtcNow" } property
                } when IsDate(property.ContainingType):
                case IInvocationOperation
                {
                    TargetMethod: { Name: "GetUtcNow" or "GetLocalNow" } method
                } when GrpcSymbols.DerivesFrom(method.ContainingType, symbols.TimeProvider):
                    return operation;
                case IPropertyReferenceOperation { Instance: { } instance } part
                    when IsDate(part.Property.ContainingType) && IsDate(part.Type):
                    operation = instance;
                    break;
                case IInvocationOperation
                {
                    Instance: { } instance,
                    TargetMethod: { Name: "ToUniversalTime" or "ToLocalTime" } conversion
                } when IsDate(conversion.ContainingType):
                    operation = instance;
                    break;
                default:
                    return null;
            }
        }

        return null;
    }

    public double? DurationTicks(IOperation? expression, CancellationToken cancellationToken)
    {
        if (expression is null)
            return null;

        var value = symbols.Locals.Resolve(expression, cancellationToken);
        if (!GrpcSymbols.Is(value.Type, symbols.TimeSpan))
            return null;
        if (
            value is IDefaultValueOperation
            || value is IFieldReferenceOperation { Field.Name: "Zero" } field
                && GrpcSymbols.Is(field.Field.ContainingType, symbols.TimeSpan)
        )
            return 0;

        var (arguments, defaultUnit) = value switch
        {
            IObjectCreationOperation { Initializer: null } creation => (
                creation.Arguments,
                "Ticks"
            ),
            IInvocationOperation { TargetMethod: { IsStatic: true } factory } call
                when GrpcSymbols.Is(factory.ContainingType, symbols.TimeSpan)
                    && factory.Name.StartsWith("From", StringComparison.Ordinal) => (
                call.Arguments,
                factory.Name.Substring("From".Length)
            ),
            _ => default,
        };
        if (arguments.IsDefault)
            return null;

        // Newer factories split the value into optional units, for example milliseconds and microseconds.
        double ticks = 0;
        foreach (var argument in arguments)
        {
            var unit = argument.Parameter?.Name is "value" ? defaultUnit : argument.Parameter?.Name;
            if (Number(argument.Value, cancellationToken) * TicksPer(unit) is not { } part)
                return null;
            ticks += part;
        }

        return ticks is >= long.MinValue and < long.MaxValue ? Math.Truncate(ticks) : null;
    }

    public double? Number(IOperation? expression, CancellationToken cancellationToken)
    {
        if (expression is null)
            return null;

        var value = expression.ConstantValue.HasValue
            ? expression
            : symbols.Locals.Resolve(expression, cancellationToken);
        if (
            value.ConstantValue is not { HasValue: true, Value: { } number }
            || number
                is not (
                    sbyte
                    or byte
                    or short
                    or ushort
                    or int
                    or uint
                    or long
                    or ulong
                    or float
                    or double
                    or decimal
                )
        )
            return null;

        var converted = Convert.ToDouble(number, CultureInfo.InvariantCulture);
        return double.IsNaN(converted) || double.IsInfinity(converted) ? null : converted;
    }

    private static bool IsShift(string method) =>
        method
            is "Add"
                or "Subtract"
                or "AddTicks"
                or "AddMicroseconds"
                or "AddMilliseconds"
                or "AddSeconds"
                or "AddMinutes"
                or "AddHours"
                or "AddDays"
                or "AddMonths"
                or "AddYears";

    private static long? TicksPer(string? unit) =>
        unit?.ToLowerInvariant() switch
        {
            "days" => TimeSpan.TicksPerDay,
            "hours" => TimeSpan.TicksPerHour,
            "minutes" => TimeSpan.TicksPerMinute,
            "seconds" => TimeSpan.TicksPerSecond,
            "milliseconds" => TimeSpan.TicksPerMillisecond,
            "microseconds" => 10,
            "ticks" => 1,
            _ => null,
        };

    private bool IsDate(ITypeSymbol? type) =>
        type?.SpecialType == SpecialType.System_DateTime
        || GrpcSymbols.Is(type, symbols.DateTimeOffset);
}
