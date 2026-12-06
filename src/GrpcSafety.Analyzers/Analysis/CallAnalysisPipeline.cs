using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Configuration;
using GrpcSafety.Analyzers.Protobuf;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Analysis;

internal sealed class CallAnalysisPipeline
{
    private readonly ImmutableArray<AdditionalText> _additionalFiles;
    private readonly IClientConfigurationResolver _clientConfigurations;
    private readonly IRetryPolicyResolver _retryPolicies;
    private readonly IProtoContractResolver _protoContracts;
    private readonly RpcHandlerRecognizer _handlers;
    private readonly LocalValueResolver _locals;
    private readonly CallArgumentResolver _arguments;
    private readonly DeadlineResolver _deadlines;
    private readonly CancellationTokenResolver _cancellation;

    public CallAnalysisPipeline(
        GrpcSymbols symbols,
        ImmutableArray<AdditionalText> additionalFiles,
        ClientRegistrationIndex? registrations = null,
        IProtoContractResolver? protoContracts = null
    )
    {
        _additionalFiles = additionalFiles;
        _clientConfigurations = new ClientConfigurationResolver(
            symbols,
            registrations ?? new ClientRegistrationIndex(symbols)
        );
        _retryPolicies = new RetryPolicyResolver(symbols);
        _protoContracts = protoContracts ?? new ProtoContractResolver();
        _handlers = new RpcHandlerRecognizer(symbols);
        _locals = new LocalValueResolver(symbols.Compilation);
        _arguments = new CallArgumentResolver(symbols, _locals);
        _deadlines = new DeadlineResolver(symbols, _locals);
        _cancellation = new CancellationTokenResolver(symbols, _locals);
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

        var arguments = _arguments.Resolve(call, cancellationToken);
        var deadline = _deadlines.Resolve(call, arguments, parent, cancellationToken);
        var missingCancellation =
            parent is not null
            && configuration.ContextPropagation is ProtectionState.Unprotected
            && _cancellation.IsDefinitelyMissing(arguments, cancellationToken);
        var retry = _retryPolicies.Resolve(
            call,
            configuration,
            _protoContracts,
            _additionalFiles,
            cancellationToken
        );
        int? parentContextPosition =
            parent is not null && _locals.IsStable(parent, cancellationToken)
                ? parent
                    .Locations.FirstOrDefault(location =>
                        location.SourceTree == call.Invocation.Syntax.SyntaxTree
                    )
                    ?.SourceSpan.Start
                : null;

        return CallSafetyClassifier.Classify(
            deadline.Protection,
            inheritedDeadline,
            parent is not null,
            retry,
            missingCancellation,
            deadline.InvalidKind,
            parentContextPosition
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
