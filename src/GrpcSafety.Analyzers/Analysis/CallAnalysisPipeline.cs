using System.Collections.Immutable;
using System.Threading;
using GrpcSafety.Analyzers.Configuration;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Analysis;

internal sealed class CallAnalysisPipeline
{
    private readonly ImmutableArray<AdditionalText> _additionalFiles;
    private readonly IClientConfigurationResolver _clientConfigurations;
    private readonly IRetryPolicyResolver _retryPolicies;
    private readonly RpcHandlerRecognizer _handlers;
    private readonly DeadlineResolver _deadlines;

    public CallAnalysisPipeline(
        GrpcSymbols symbols,
        ImmutableArray<AdditionalText> additionalFiles
    )
    {
        _additionalFiles = additionalFiles;
        _clientConfigurations = new ClientConfigurationResolver(
            symbols,
            new ClientRegistrationIndex(symbols)
        );
        _retryPolicies = new RetryPolicyResolver(symbols);
        _handlers = new RpcHandlerRecognizer(symbols);
        _deadlines = new DeadlineResolver(symbols);
    }

    public CallSafetyClassification Analyze(
        GrpcCall call,
        GrpcSafetyOptions options,
        CancellationToken cancellationToken
    )
    {
        var configuration = _clientConfigurations.Resolve(call, cancellationToken);
        var enclosing = _handlers.FindEnclosingSymbol(call, cancellationToken);
        var parent = _handlers.FindContext(enclosing, cancellationToken);
        var inheritedDeadline = ResolveInheritedDeadline(configuration, enclosing, parent, options);

        var deadline = _deadlines.Resolve(call, parent, cancellationToken);
        var retry = _retryPolicies.Resolve(
            call,
            configuration,
            null,
            _additionalFiles,
            cancellationToken
        );
        return CallSafetyClassifier.Classify(
            deadline,
            inheritedDeadline,
            parent is not null,
            retry
        );
    }

    private ProtectionState ResolveInheritedDeadline(
        ClientConfiguration configuration,
        ISymbol? enclosing,
        IParameterSymbol? parent,
        GrpcSafetyOptions options
    )
    {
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
