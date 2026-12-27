using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Configuration;
using GrpcSafety.Analyzers.Protobuf;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Analysis;

internal sealed class CallAnalysisPipeline
{
    private readonly GrpcSymbols _symbols;
    private readonly IClientConfigurationResolver _clientConfigurations;
    private readonly IRetryPolicyResolver _retryPolicies;
    private readonly RpcHandlerRecognizer _handlers;
    private readonly LocalValueResolver _locals;
    private readonly CallArgumentResolver _arguments;
    private readonly DeadlineResolver _deadlines;
    private readonly CancellationTokenResolver _cancellation;

    public CallAnalysisPipeline(
        GrpcSymbols symbols,
        IProtoContractResolver protoContracts,
        ClientRegistrationIndex? registrations = null
    )
    {
        _symbols = symbols;
        _clientConfigurations = new ClientConfigurationResolver(
            symbols,
            registrations ?? new ClientRegistrationIndex(symbols)
        );
        _retryPolicies = new RetryPolicyResolver(symbols, protoContracts);
        _handlers = new RpcHandlerRecognizer(symbols);
        _locals = symbols.Locals;
        _arguments = new CallArgumentResolver(symbols, _locals);
        _deadlines = new DeadlineResolver(symbols);
        _cancellation = new CancellationTokenResolver(symbols, _locals);
    }

    public CallSafetyClassification Analyze(
        GrpcCall call,
        GrpcSafetyOptions options,
        CancellationToken cancellationToken
    )
    {
        var configuration = _clientConfigurations.Resolve(call, cancellationToken).Apply(options);
        if (call.IsCodeFirst && !configuration.IsRegistrationResolved)
            return default; // The interface may belong to a service in the same process.

        var enclosing = _handlers.FindEnclosingSymbol(call, cancellationToken);
        var parent = _handlers.FindContext(enclosing, cancellationToken);
        var inheritedDeadline = options.IsProtectedClient(call.ClientType)
            ? ProtectionState.Protected
            : ResolveInheritedDeadline(configuration, enclosing, parent, options);

        var arguments = _arguments.Resolve(call, cancellationToken);
        var deadline = _deadlines.Resolve(call, arguments, parent, cancellationToken);
        var protection =
            deadline.Protection is ProtectionState.Unprotected
            && !options.RequireStreamingDeadline
            && _symbols.IsStreaming(call.Invocation.TargetMethod)
                ? ProtectionState.Unknown
                : deadline.Protection;
        var missingCancellation =
            parent is not null
            && configuration.ContextPropagation is ProtectionState.Unprotected
            && _cancellation.IsDefinitelyMissing(arguments, cancellationToken);
        var retry = _retryPolicies.Resolve(call, configuration, options, cancellationToken);
        var parentContextPosition = parent is null
            ? null
            : _handlers.FindStablePosition(
                parent,
                call.Invocation.Syntax.SyntaxTree,
                cancellationToken
            );

        return CallSafetyClassifier.Classify(
            protection,
            inheritedDeadline,
            parent is not null,
            retry,
            missingCancellation,
            deadline.Problem,
            parentContextPosition,
            configuration.ContextPropagation is ProtectionState.Unprotected
                ? deadline.UnboundedChild
                : null,
            configuration.Obstacle
        );
    }

    private ProtectionState ResolveInheritedDeadline(
        ClientConfiguration configuration,
        ISymbol? enclosing,
        IParameterSymbol? parent,
        GrpcSafetyOptions options
    )
    {
        if (configuration.AddsDeadline)
            return ProtectionState.Protected;
        if (!configuration.IsRegistrationResolved && options.Strict)
            return ProtectionState.Unprotected;
        if (configuration.ContextPropagation is not ProtectionState.Protected || parent is not null)
            return configuration.ContextPropagation;

        return
            configuration.SuppressContextNotFoundErrors
            && _handlers.IsHostedServiceEntryPoint(enclosing)
            ? ProtectionState.Unprotected
            : ProtectionState.Unknown;
    }
}
