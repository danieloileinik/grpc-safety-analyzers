using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Analysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class DeadlineResolver
{
    private readonly GrpcSymbols _symbols;
    private readonly LocalValueResolver _locals;
    private readonly TimeExpressionResolver _time;
    private readonly ParentDeadlineResolver _parentDeadlines;

    public DeadlineResolver(GrpcSymbols symbols)
    {
        _symbols = symbols;
        _locals = symbols.Locals;
        _time = new TimeExpressionResolver(symbols);
        _parentDeadlines = new ParentDeadlineResolver(symbols, _locals, _time);
    }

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
        var operation = value is null ? null : _locals.Resolve(value, cancellationToken);
        if (
            operation is IObjectCreationOperation nullable
            && GrpcSymbols.IsNullableDateTime(nullable.Type)
        )
        {
            operation = nullable.Arguments.IsEmpty
                ? null
                : _locals.Resolve(nullable.Arguments[0].Value, cancellationToken);
        }

        var date = operation is null ? null : ReadDateTimeConstructor(operation);
        if (
            operation is null
            || operation.ConstantValue is { HasValue: true, Value: null }
            || operation is IDefaultValueOperation && GrpcSymbols.IsNullableDateTime(operation.Type)
            || operation
                is IFieldReferenceOperation
                {
                    Field:
                    { Name: "MaxValue", ContainingType.SpecialType: SpecialType.System_DateTime }
                }
            || date == DateTime.MaxValue
        )
            return arguments.HasKnownAbsentPropagationToken
                ? new DeadlineEvidence(ProtectionState.Unprotected)
                : default;

        var problem = date switch
        {
            { } known when known == DateTime.MinValue => DiagnosticDescriptors.ExpiredDeadline,
            { Kind: not DateTimeKind.Utc } => DiagnosticDescriptors.InvalidDeadlineKind,
            null
                when context is not null
                    && _parentDeadlines.IsUnguardedShift(operation, context, cancellationToken) =>
                DiagnosticDescriptors.ShiftedParentDeadline,
            null => CheckClock(operation, cancellationToken),
            _ => null,
        };
        ImmutableArray<SyntaxNode> runtimeOffsets = [];
        var clock =
            problem is null && date is null
                ? _time.FindClock(operation, cancellationToken, out runtimeOffsets)
                : null;
        if (
            clock is not null
            && DeadlineReuseDetector.IsReused(call.Invocation.Syntax, clock.Syntax)
            && runtimeOffsets.All(offset =>
                DeadlineReuseDetector.IsReused(call.Invocation.Syntax, offset)
            )
        )
            problem = DiagnosticDescriptors.ReusedDeadline;

        var expression =
            value is not null
            && value.Syntax.SyntaxTree == call.Invocation.Syntax.SyntaxTree
            && call.Invocation.Syntax.Span.Contains(value.Syntax.Span)
                ? value.Syntax
                : arguments.Options?.Syntax ?? call.Invocation.Syntax;
        if (problem is not null)
            return new DeadlineEvidence(
                ProtectionState.Unknown,
                (problem, expression.GetLocation())
            );

        if (
            date is not null
            || context is not null
                && _parentDeadlines.IsInherited(operation, context, cancellationToken)
        )
            return new DeadlineEvidence(ProtectionState.Protected);

        return new DeadlineEvidence(
            ProtectionState.Unknown,
            unboundedChild: clock is null || context is null ? null : expression.GetLocation()
        );
    }

    // Never consult the analyzer host's wall clock. Only follow clock-relative expressions.
    private DiagnosticDescriptor? CheckClock(
        IOperation operation,
        CancellationToken cancellationToken
    )
    {
        var mayBeFuture = false;
        var invalidKind = false;
        for (var depth = 0; depth <= 32; depth++)
        {
            operation = _locals.Resolve(operation, cancellationToken);
            if (_time.TryGetShift(operation, cancellationToken, out var origin, out var sign))
            {
                // A runtime offset hides the expiry but never changes the kind of the clock.
                mayBeFuture |= sign is not <= 0;
                operation = origin;
                continue;
            }

            switch (operation)
            {
                case IFieldReferenceOperation
                {
                    Field:
                    { Name: "MinValue", ContainingType.SpecialType: SpecialType.System_DateTime }
                }:
                case IDefaultValueOperation { Type.SpecialType: SpecialType.System_DateTime }:
                    return mayBeFuture ? null : DiagnosticDescriptors.ExpiredDeadline;
                case IPropertyReferenceOperation
                {
                    Property: { IsStatic: true, Name: "Now" or "Today" or "UtcNow" } property
                }
                    when property.ContainingType.SpecialType == SpecialType.System_DateTime
                        || GrpcSymbols.Is(property.ContainingType, _symbols.DateTimeOffset):
                    if (
                        invalidKind
                        || property.ContainingType.SpecialType == SpecialType.System_DateTime
                            && property.Name != "UtcNow"
                    )
                        return DiagnosticDescriptors.InvalidDeadlineKind;
                    return mayBeFuture ? null : DiagnosticDescriptors.ExpiredDeadline;
                case IPropertyReferenceOperation
                {
                    Property: { Name: "Date" } property,
                    Instance: { } instance
                } when property.ContainingType.SpecialType == SpecialType.System_DateTime:
                    operation = instance;
                    break;
                case IPropertyReferenceOperation
                {
                    Property:
                    { Name: "DateTime" or "LocalDateTime" or "UtcDateTime" or "Date" } property,
                    Instance: { } instance
                } when GrpcSymbols.Is(property.ContainingType, _symbols.DateTimeOffset):
                    invalidKind |= property.Name != "UtcDateTime";
                    operation = instance;
                    break;
                case IInvocationOperation
                {
                    TargetMethod:
                    {
                        Name: "ToLocalTime",
                        ContainingType.SpecialType: SpecialType.System_DateTime
                    },
                    Instance: { } instance
                }:
                    invalidKind = true;
                    operation = instance;
                    break;
                // DateTimeOffset.MaxValue converts to a value that gRPC accepts.
                case IFieldReferenceOperation { Field.IsStatic: true }:
                    return null;
                default:
                    return invalidKind ? DiagnosticDescriptors.InvalidDeadlineKind : null;
            }
        }

        return null;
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
