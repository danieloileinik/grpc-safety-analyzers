using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Analysis;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Configuration;

internal sealed class ClientConfigurationResolver(
    GrpcSymbols symbols,
    ClientRegistrationIndex registrations
) : IClientConfigurationResolver
{
    private readonly INamedTypeSymbol? _clientFactory = symbols.Compilation.GetTypeByMetadataName(
        "Grpc.Net.ClientFactory.GrpcClientFactory"
    );
    private readonly INamedTypeSymbol? _codeFirstFactory =
        symbols.Compilation.GetTypeByMetadataName("ProtoBuf.Grpc.Client.GrpcClientFactory");
    private readonly INamedTypeSymbol? _providerExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions"
        );
    private readonly InjectedClientResolver _injectedClients = new(symbols);
    private readonly InterceptorReader _interceptors = new(symbols);
    private readonly ReadOnlyMemberResolver _members = new(symbols);

    public ClientConfiguration Resolve(GrpcCall call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var instance = ResolveReceiver(call.Invocation.Instance, cancellationToken);
        if (
            instance
                is ILocalReferenceOperation
                    or IFieldReferenceOperation
                    or IParameterReferenceOperation
            || (!call.IsCallInvoker && instance is IPropertyReferenceOperation)
        )
        {
            return
                _injectedClients.FindClient(instance, cancellationToken) is { } injected
                && SymbolEqualityComparer.Default.Equals(injected, call.ClientType)
                ? registrations.Resolve(injected, cancellationToken)
                : ClientConfiguration.Unresolved("the origin of the client is unknown");
        }

        if (call.IsCallInvoker)
            return ResolveInvoker(instance, cancellationToken);
        if (call.ClientType is not { } client)
            return ClientConfiguration.Opaque("the type of the client is unknown");

        return instance switch
        {
            IInvocationOperation
            {
                TargetMethod: { TypeArguments: { Length: 1 } types } factory
            } source when SymbolEqualityComparer.Default.Equals(types[0], client) => ResolveFactory(
                source,
                factory.ReducedFrom ?? factory,
                client,
                cancellationToken
            ),
            IObjectCreationOperation { Initializer: null, Constructor: { } constructor } creation
                when SymbolEqualityComparer.Default.Equals(creation.Type, client)
                    && symbols.HasGeneratorAttribute(constructor) => ResolveTransport(
                creation,
                cancellationToken
            ),
            _ when call.IsCodeFirst => ClientConfiguration.Unresolved(
                "the origin of the client is unknown"
            ),
            _ => ClientConfiguration.Opaque("the client is created in an unsupported way"),
        };
    }

    private ClientConfiguration ResolveFactory(
        IInvocationOperation source,
        IMethodSymbol factory,
        INamedTypeSymbol client,
        CancellationToken cancellationToken
    )
    {
        return factory.Name switch
        {
            "GetRequiredService"
            or "GetService" when GrpcSymbols.Is(factory.ContainingType, _providerExtensions) =>
                registrations.Resolve(client, cancellationToken),
            "CreateClient" when GrpcSymbols.DerivesFrom(factory.ContainingType, _clientFactory) =>
                registrations.ResolveNamed(client, source.Arguments[0].Value, cancellationToken),
            "CreateGrpcService" when GrpcSymbols.Is(factory.ContainingType, _codeFirstFactory) =>
                ResolveTransport(source, cancellationToken),
            _ when client.TypeKind is TypeKind.Interface => ClientConfiguration.Unresolved(
                "the origin of the client is unknown"
            ),
            _ => ClientConfiguration.Opaque($"'{factory.Name}' returns an unknown client"),
        };
    }

    // Generated constructors and code-first factories accept either a channel or a call invoker.
    private ClientConfiguration ResolveTransport(
        IOperation source,
        CancellationToken cancellationToken
    )
    {
        foreach (var argument in source.ChildOperations.OfType<IArgumentOperation>())
        {
            var isInvoker = GrpcSymbols.Is(argument.Parameter?.Type, symbols.CallInvoker);
            if (!isInvoker && !GrpcSymbols.Is(argument.Parameter?.Type, symbols.ChannelBase))
                continue;

            var transport = ResolveReceiver(argument.Value, cancellationToken);
            return isInvoker
                ? ResolveInvoker(transport, cancellationToken)
                : ResolveChannel(transport, cancellationToken);
        }

        return ClientConfiguration.Opaque("the client has no known channel");
    }

    private IOperation? ResolveReceiver(IOperation? operation, CancellationToken cancellationToken)
    {
        operation = UnwrapReceiver(operation);
        return operation is null ? null : _members.Follow(operation, cancellationToken);
    }

    private static IOperation? UnwrapReceiver(IOperation? operation)
    {
        operation = LocalValueResolver.Unwrap(operation);
        while (operation is IConditionalAccessInstanceOperation)
        {
            var parent = operation.Parent;
            while (parent is not null and not IConditionalAccessOperation)
                parent = parent.Parent;

            operation = parent is IConditionalAccessOperation conditionalAccess
                ? LocalValueResolver.Unwrap(conditionalAccess.Operation)
                : null;
        }

        return operation;
    }

    private ClientConfiguration ResolveInvoker(
        IOperation? operation,
        CancellationToken cancellationToken
    )
    {
        if (
            operation is IInvocationOperation interception
            && _interceptors.ReadInterception(interception, cancellationToken)
                is var (source, interceptors)
        )
        {
            var target = ResolveReceiver(source.Value, cancellationToken);
            var configuration = GrpcSymbols.Is(source.Parameter?.Type, symbols.CallInvoker)
                ? ResolveInvoker(target, cancellationToken)
                : ResolveChannel(target, cancellationToken);
            return configuration.Intercept(interceptors);
        }

        return
            operation is IInvocationOperation { TargetMethod.Name: "CreateCallInvoker" } invocation
            && GrpcSymbols.Is(invocation.TargetMethod.ContainingType, symbols.Channel)
            ? ResolveChannel(
                ResolveReceiver(invocation.Instance, cancellationToken),
                cancellationToken
            )
            : ClientConfiguration.Opaque("the call invoker may intercept calls");
    }

    private ClientConfiguration ResolveChannel(
        IOperation? operation,
        CancellationToken cancellationToken
    )
    {
        if (
            operation
                is not IInvocationOperation
                {
                    TargetMethod: { Name: "ForAddress", IsStatic: true }
                } invocation
            || !GrpcSymbols.Is(invocation.TargetMethod.ContainingType, symbols.Channel)
        )
            return ClientConfiguration.Opaque("the origin of the channel is unknown");

        var options = invocation.Arguments.FirstOrDefault(argument =>
            GrpcSymbols.Is(argument.Parameter?.Type, symbols.ChannelOptions)
        );
        var value = LocalValueResolver.Unwrap(options?.Value);

        var reader = new ChannelConfigurationReader(symbols);
        return value is null || reader.ReadOptions(value, cancellationToken)
            ? new ClientConfiguration(true, ProtectionState.Unprotected, reader.Configuration)
            : ClientConfiguration.Opaque(reader.Obstacle);
    }
}
