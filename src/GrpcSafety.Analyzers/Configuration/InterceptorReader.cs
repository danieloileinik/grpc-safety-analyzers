using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Configuration;

// Finds the types of the interceptors that a client uses.
internal sealed class InterceptorReader(GrpcSymbols symbols)
{
    private readonly INamedTypeSymbol? _builderExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.GrpcHttpClientBuilderExtensions"
        );
    private readonly INamedTypeSymbol? _channelExtensions =
        symbols.Compilation.GetTypeByMetadataName("Grpc.Core.Interceptors.ChannelExtensions");
    private readonly INamedTypeSymbol? _interceptor = symbols.Compilation.GetTypeByMetadataName(
        "Grpc.Core.Interceptors.Interceptor"
    );
    private readonly INamedTypeSymbol? _invokerExtensions =
        symbols.Compilation.GetTypeByMetadataName("Grpc.Core.Interceptors.CallInvokerExtensions");

    // Reads AddInterceptor<T>() and AddInterceptor(services => ...).
    public ImmutableArray<ITypeSymbol>? ReadRegistration(
        IInvocationOperation call,
        CancellationToken cancellationToken
    )
    {
        var method = call.TargetMethod;
        if (
            method.Name is not "AddInterceptor"
            || !GrpcSymbols.Is(method.ContainingType, _builderExtensions)
        )
            return null;
        if (method.TypeArguments is { Length: 1 } types)
            return ReadType(types[0]);

        var factory = call.Arguments.FirstOrDefault(argument =>
            argument.Parameter?.Type.TypeKind is TypeKind.Delegate
        );
        return
            factory is not null
            && symbols.Locals.ResolveLambda(factory.Value, cancellationToken) is { } lambda
            && lambda.Body.Descendants().OfType<IReturnOperation>().ToArray()
                is { Length: 1 } returns
            ? ReadValue(returns[0].ReturnedValue, cancellationToken)
            : null;
    }

    // Reads channel.Intercept(...) and invoker.Intercept(...).
    public (IArgumentOperation Source, ImmutableArray<ITypeSymbol> Types)? ReadInterception(
        IInvocationOperation call,
        CancellationToken cancellationToken
    ) =>
        call is { TargetMethod.Name: "Intercept", Arguments: { Length: 2 } arguments }
        && (
            GrpcSymbols.Is(call.TargetMethod.ContainingType, _channelExtensions)
            || GrpcSymbols.Is(call.TargetMethod.ContainingType, _invokerExtensions)
        )
        && ReadValue(arguments[1].Value, cancellationToken) is { } types
            ? (arguments[0], types)
            : null;

    private ImmutableArray<ITypeSymbol>? ReadValue(
        IOperation? value,
        CancellationToken cancellationToken
    )
    {
        if (LocalValueResolver.Unwrap(value) is not { } operation)
            return null;
        if (operation is not IArrayCreationOperation { Initializer: { } items })
            return ReadType(symbols.Locals.Resolve(operation, cancellationToken).Type);

        var types = ImmutableArray.CreateBuilder<ITypeSymbol>();
        foreach (var item in items.ElementValues)
        {
            if (ReadValue(item, cancellationToken) is not { } found)
                return null;

            types.AddRange(found);
        }

        return types.ToImmutable();
    }

    // The base type does not tell which interceptor runs.
    private ImmutableArray<ITypeSymbol>? ReadType(ITypeSymbol? type) =>
        type is INamedTypeSymbol named
        && GrpcSymbols.DerivesFrom(named, _interceptor)
        && !GrpcSymbols.Is(named, _interceptor)
            ? [named]
            : null;
}
