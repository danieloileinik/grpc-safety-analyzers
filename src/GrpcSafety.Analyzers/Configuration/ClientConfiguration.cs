using GrpcSafety.Analyzers.Analysis;

namespace GrpcSafety.Analyzers.Configuration;

internal readonly struct ClientConfiguration(
    bool isRegistrationResolved,
    ProtectionState contextPropagation,
    ChannelRetryConfiguration? retry = null,
    bool suppressContextNotFoundErrors = false
)
{
    public bool IsRegistrationResolved { get; } = isRegistrationResolved;
    public ProtectionState ContextPropagation { get; } = contextPropagation;
    public ChannelRetryConfiguration? Retry { get; } = retry;
    public bool SuppressContextNotFoundErrors { get; } = suppressContextNotFoundErrors;

    public static ClientConfiguration Unresolved => default;

    public static ClientConfiguration Opaque => new(true, ProtectionState.Unknown);
}
