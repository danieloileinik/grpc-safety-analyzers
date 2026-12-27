using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class CallArgumentResolver(GrpcSymbols symbols, LocalValueResolver locals)
{
    public CallArguments Resolve(GrpcCall call, CancellationToken cancellationToken)
    {
        var arguments = call.Invocation.Arguments;
        if (call.IsCodeFirst)
        {
            var context = arguments.First(argument =>
                GrpcSymbols.Is(argument.Parameter?.Type, symbols.CallContext)
            );
            return ResolveContext(context.Value, cancellationToken);
        }

        var options = arguments.FirstOrDefault(argument =>
            GrpcSymbols.Is(argument.Parameter?.Type, symbols.CallOptions)
        );

        return options is null
            ? new CallArguments(
                ReadArgument(arguments, "deadline"),
                ReadArgument(arguments, "cancellationToken"),
                true
            )
            : ResolveOptions(options.Value, cancellationToken);
    }

    // A code-first call context wraps call options or a cancellation token.
    private CallArguments ResolveContext(IOperation context, CancellationToken cancellationToken)
    {
        var missing = default(CallArgument);
        switch (locals.Resolve(context, cancellationToken))
        {
            case IDefaultValueOperation:
            case IObjectCreationOperation { Arguments.IsEmpty: true, Initializer: null }:
            case IFieldReferenceOperation { Field: { Name: "Default", IsStatic: true } field }
                when GrpcSymbols.Is(field.ContainingType, symbols.CallContext):
                return new CallArguments(missing, missing, true, context);
            case IConversionOperation { OperatorMethod: not null, Operand: var source }
                when GrpcSymbols.Is(source.Type, symbols.CancellationToken):
                return new CallArguments(missing, new CallArgument(source), true, context);
            case IConversionOperation { OperatorMethod: not null, Operand: var source }
                when GrpcSymbols.Is(source.Type, symbols.CallOptions):
                return ResolveOptions(source, cancellationToken);
            case IObjectCreationOperation { Initializer: null } creation
                when creation.Arguments.FirstOrDefault(argument =>
                    GrpcSymbols.Is(argument.Parameter?.Type, symbols.CallOptions)
                )
                    is { } options:
                return ResolveOptions(options.Value, cancellationToken);
            default:
                return new CallArguments(null, null, false, context);
        }
    }

    private CallArguments ResolveOptions(IOperation options, CancellationToken cancellationToken)
    {
        CallArgument? deadline = null;
        CallArgument? cancellation = null;
        bool? noPropagationToken = null;
        var current = locals.Resolve(options, cancellationToken);
        for (var depth = 0; depth <= 32; depth++)
        {
            if (
                current is IDefaultValueOperation
                && GrpcSymbols.Is(current.Type, symbols.CallOptions)
            )
                return new CallArguments(
                    deadline ?? default(CallArgument),
                    cancellation ?? default(CallArgument),
                    noPropagationToken ?? true,
                    options
                );

            if (
                current
                    is IObjectCreationOperation
                    {
                        Initializer: null or { Initializers.IsEmpty: true }
                    } creation
                && GrpcSymbols.Is(creation.Type, symbols.CallOptions)
            )
            {
                var token = ReadArgument(creation.Arguments, "propagationToken").Value;
                return new CallArguments(
                    deadline ?? ReadArgument(creation.Arguments, "deadline"),
                    cancellation ?? ReadArgument(creation.Arguments, "cancellationToken"),
                    noPropagationToken ?? (token is null || IsNull(token, cancellationToken)),
                    options
                );
            }

            if (
                current
                    is not IInvocationOperation
                    {
                        Instance: { } receiver,
                        Arguments.Length: 1
                    } invocation
                || !GrpcSymbols.Is(invocation.TargetMethod.ContainingType, symbols.CallOptions)
            )
                break;

            switch (invocation.TargetMethod.Name)
            {
                case "WithDeadline":
                    deadline ??= new CallArgument(invocation.Arguments[0].Value);
                    break;
                case "WithCancellationToken":
                    cancellation ??= new CallArgument(invocation.Arguments[0].Value);
                    break;
                case "WithPropagationToken":
                    noPropagationToken ??= IsNull(invocation.Arguments[0].Value, cancellationToken);
                    break;
                case "WithHeaders" or "WithWriteOptions" or "WithCredentials" or "WithWaitForReady":
                    break;
                default:
                    return new CallArguments(deadline, cancellation, false, options);
            }

            current = locals.Resolve(receiver, cancellationToken);
        }

        return new CallArguments(deadline, cancellation, noPropagationToken is true, options);
    }

    private bool IsNull(IOperation operation, CancellationToken cancellationToken) =>
        locals.Resolve(operation, cancellationToken).ConstantValue
            is { HasValue: true, Value: null };

    private static CallArgument ReadArgument(
        ImmutableArray<IArgumentOperation> arguments,
        string name
    )
    {
        return new CallArgument(
            arguments.FirstOrDefault(argument => argument.Parameter?.Name == name)?.Value
        );
    }
}
