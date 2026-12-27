using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

// Framework transports cannot bound a call. A custom handler or HttpClient.Timeout can.
internal sealed class TransportHandlerRecognizer(GrpcSymbols symbols)
{
    public bool IsTransport(IOperation operation, CancellationToken cancellationToken)
    {
        var value = symbols.Locals.Resolve(operation, cancellationToken);

        return value.ConstantValue is { HasValue: true, Value: null }
            || GrpcSymbols.Is(value.Type, symbols.SocketsHttpHandler)
            // HttpClientHandler is not sealed, so its static type alone proves nothing.
            || value is IObjectCreationOperation
                && GrpcSymbols.Is(value.Type, symbols.HttpClientHandler);
    }

    public bool ReturnsTransport(
        IInvocationOperation invocation,
        CancellationToken cancellationToken
    )
    {
        var factory = invocation.Arguments.FirstOrDefault(argument =>
            argument.Parameter?.Type.TypeKind is TypeKind.Delegate
        );
        if (
            factory is null
            || symbols.Locals.ResolveLambda(factory.Value, cancellationToken) is not { } lambda
        )
            return false;

        var returns = lambda
            .Body.Descendants()
            .OfType<IReturnOperation>()
            .Where(item => ReferenceEquals(FindFunction(item), lambda))
            .ToArray();

        return returns.Length > 0
            && returns.All(item =>
                item.ReturnedValue is { } value && IsTransport(value, cancellationToken)
            );
    }

    // Certificate callbacks and other nested functions have their own return values.
    private static IOperation? FindFunction(IOperation operation)
    {
        var current = operation.Parent;
        while (current is not (null or IAnonymousFunctionOperation or ILocalFunctionOperation))
            current = current.Parent;

        return current;
    }
}
