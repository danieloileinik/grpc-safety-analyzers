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

    private CallArguments ResolveOptions(IOperation options, CancellationToken cancellationToken)
    {
        CallArgument? deadline = null;
        CallArgument? cancellation = null;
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
                    true,
                    options
                );

            if (
                current is IObjectCreationOperation { Initializer: null } creation
                && GrpcSymbols.Is(creation.Type, symbols.CallOptions)
            )
            {
                var token = ReadArgument(creation.Arguments, "propagationToken").Value;
                return new CallArguments(
                    deadline ?? ReadArgument(creation.Arguments, "deadline"),
                    cancellation ?? ReadArgument(creation.Arguments, "cancellationToken"),
                    token is null || token.ConstantValue is { HasValue: true, Value: null },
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
                case "WithHeaders" or "WithWriteOptions" or "WithCredentials" or "WithWaitForReady":
                    break;
                default:
                    return new CallArguments(deadline, cancellation, false, options);
            }

            current = locals.Resolve(receiver, cancellationToken);
        }

        return new CallArguments(deadline, cancellation, false, options);
    }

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
