using System;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Analysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class DeadlineResolver(GrpcSymbols symbols, LocalValueResolver locals)
{
    private readonly LocalValueResolver _locals = locals;

    public ProtectionState Resolve(CallArguments arguments, IParameterSymbol? context, CancellationToken cancellationToken)
    {
        if (arguments.Deadline is not { } argument)
            return ProtectionState.Unknown;

        var state = argument.Value is { } value
            ? ResolveDateTime(value, context, cancellationToken)
            : ProtectionState.Unprotected;
        return state is ProtectionState.Unprotected && !arguments.HasKnownAbsentPropagationToken
            ? ProtectionState.Unknown
            : state;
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

    private ProtectionState ResolveDateTime(IOperation operation,
        IParameterSymbol? context,
        CancellationToken cancellationToken)
    {
        operation = _locals.Resolve(operation, cancellationToken);
        if (context is not null
            && new ParentDeadlineResolver(symbols, _locals).IsInherited(operation, context, cancellationToken))
            return ProtectionState.Protected;
        if (operation.ConstantValue is { HasValue: true, Value: null }
            || (operation is IDefaultValueOperation && GrpcSymbols.IsNullableDateTime(operation.Type)) ||
            operation is IFieldReferenceOperation
            {
                Field: { Name: "MaxValue", ContainingType.SpecialType: SpecialType.System_DateTime }
            })
            return ProtectionState.Unprotected;

        return operation switch
        {
            IFieldReferenceOperation
            {
                Field: { Name: "MinValue", ContainingType.SpecialType: SpecialType.System_DateTime }
            } or IDefaultValueOperation { Type.SpecialType: SpecialType.System_DateTime } => ProtectionState
                .Protected,
            IObjectCreationOperation { Type.SpecialType: SpecialType.System_DateTime, Initializer: null } creation =>
                ResolveDateTimeConstructor(creation),
            _ => ProtectionState.Unknown
        };
    }

    private static ProtectionState ResolveDateTimeConstructor(IObjectCreationOperation creation)
    {
        if (creation.Arguments.Any(argument => !argument.Value.ConstantValue.HasValue
                                               || argument.Parameter?.Name is not ("ticks" or "kind" or "year"
                                                   or "month" or "day" or "hour" or "minute" or "second"
                                                   or "millisecond")))
            return ProtectionState.Unknown;

        object? Value(string name)
        {
            return creation.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == name)
                ?.Value.ConstantValue.Value;
        }

        try
        {
            var kind = (DateTimeKind)(int)(Value("kind") ?? (int)DateTimeKind.Unspecified);
            var value = Value("ticks") is long ticks
                ? new DateTime(ticks, kind)
                : creation.Arguments.IsEmpty
                    ? default
                    : new DateTime(
                        (int)Value("year")!,
                        (int)Value("month")!,
                        (int)Value("day")!,
                        (int)(Value("hour") ?? 0),
                        (int)(Value("minute") ?? 0),
                        (int)(Value("second") ?? 0),
                        (int)(Value("millisecond") ?? 0),
                        kind);

            return value == DateTime.MaxValue ? ProtectionState.Unprotected : ProtectionState.Protected;
        }
        catch (ArgumentException)
        {
            return ProtectionState.Unknown;
        }
    }
}
