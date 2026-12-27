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
    private readonly INamedTypeSymbol? _providerExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions"
        );
    private readonly INamedTypeSymbol? _clientFactory = symbols.Compilation.GetTypeByMetadataName(
        "Grpc.Net.ClientFactory.GrpcClientFactory"
    );
    private readonly ReadOnlyMemberResolver _members = new(symbols);
    private readonly InjectedClientResolver _injectedClients = new(symbols);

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
            var client = _injectedClients.FindClient(instance, cancellationToken);
            if (
                client is not null
                && SymbolEqualityComparer.Default.Equals(
                    client,
                    call.Invocation.TargetMethod.ContainingType
                )
            )
                return registrations.Resolve(client, cancellationToken);

            return ClientConfiguration.Unresolved;
        }

        if (call.IsCallInvoker)
            return ResolveInvoker(instance, cancellationToken);
        if (
            instance
                is IInvocationOperation
                {
                    TargetMethod:
                    {
                        Name: "GetRequiredService" or "GetService",
                        TypeArguments.Length: 1
                    } resolution
                }
            && GrpcSymbols.Is(resolution.ContainingType, _providerExtensions)
            && SymbolEqualityComparer.Default.Equals(
                resolution.TypeArguments[0],
                call.Invocation.TargetMethod.ContainingType
            )
        )
            return registrations.Resolve(
                call.Invocation.TargetMethod.ContainingType,
                cancellationToken
            );

        if (
            instance
                is IInvocationOperation
                {
                    TargetMethod: { Name: "CreateClient", TypeArguments.Length: 1 } factory
                } named
            && GrpcSymbols.DerivesFrom(factory.ContainingType, _clientFactory)
            && SymbolEqualityComparer.Default.Equals(
                factory.TypeArguments[0],
                call.Invocation.TargetMethod.ContainingType
            )
        )
            return registrations.ResolveNamed(
                call.Invocation.TargetMethod.ContainingType,
                named.Arguments[0].Value,
                cancellationToken
            );

        if (
            instance
                is not IObjectCreationOperation
                {
                    Initializer: null,
                    Constructor: { } constructor
                } creation
            || !SymbolEqualityComparer.Default.Equals(
                creation.Type,
                call.Invocation.TargetMethod.ContainingType
            )
            || !symbols.HasGeneratorAttribute(constructor)
        )
            return ClientConfiguration.Opaque;

        var channel = creation.Arguments.FirstOrDefault(argument =>
            argument.Parameter?.Name is "channel"
        );
        if (channel is not null)
            return ResolveChannel(
                ResolveReceiver(channel.Value, cancellationToken),
                cancellationToken
            );

        var invoker = creation.Arguments.FirstOrDefault(argument =>
            argument.Parameter?.Name is "callInvoker"
        );
        return invoker is null
            ? ClientConfiguration.Opaque
            : ResolveInvoker(ResolveReceiver(invoker.Value, cancellationToken), cancellationToken);
    }

    private IOperation? ResolveReceiver(IOperation? operation, CancellationToken cancellationToken)
    {
        operation = UnwrapReceiver(operation);
        if (operation is null)
            return null;

        return _members.Follow(operation, cancellationToken);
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
        return
            operation is IInvocationOperation { TargetMethod.Name: "CreateCallInvoker" } invocation
            && GrpcSymbols.Is(invocation.TargetMethod.ContainingType, symbols.Channel)
            ? ResolveChannel(
                ResolveReceiver(invocation.Instance, cancellationToken),
                cancellationToken
            )
            : ClientConfiguration.Opaque;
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
            return ClientConfiguration.Opaque;

        var options = invocation.Arguments.FirstOrDefault(argument =>
            GrpcSymbols.Is(argument.Parameter?.Type, symbols.ChannelOptions)
        );
        var value = LocalValueResolver.Unwrap(options?.Value);

        var reader = new ChannelConfigurationReader(symbols);
        return value is null || reader.ReadOptions(value, cancellationToken)
            ? new ClientConfiguration(true, ProtectionState.Unprotected, reader.Configuration)
            : ClientConfiguration.Opaque;
    }
}
