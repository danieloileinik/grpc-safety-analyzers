using GrpcSafety.Analyzers.Analysis;

namespace GrpcSafety.Analyzers.Configuration;

internal readonly struct ClientConfiguration(
    bool isRegistrationResolved,
    ProtectionState contextPropagation,
    ChannelRetryConfiguration? retry = null,
    bool suppressContextNotFoundErrors = false,
    string? obstacle = null
)
{
    public bool IsRegistrationResolved { get; } = isRegistrationResolved;
    public ProtectionState ContextPropagation { get; } = contextPropagation;
    public ChannelRetryConfiguration? Retry { get; } = retry;
    public bool SuppressContextNotFoundErrors { get; } = suppressContextNotFoundErrors;

    // Explains why the setup of the client could not be read.
    public string? Obstacle { get; } = obstacle;

    // No setup was found. Strict mode treats such a client as unprotected.
    public static ClientConfiguration Unresolved(string obstacle) =>
        new(false, ProtectionState.Unknown, obstacle: obstacle);

    // A setup was found, but it can protect calls in a way that the analyzer cannot verify.
    public static ClientConfiguration Opaque(string obstacle) =>
        new(true, ProtectionState.Unknown, obstacle: obstacle);
}
