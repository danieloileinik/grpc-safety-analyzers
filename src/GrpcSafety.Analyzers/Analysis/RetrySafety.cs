using GrpcSafety.Analyzers.Protobuf;

namespace GrpcSafety.Analyzers.Analysis;

internal readonly struct RetrySafety(
    ProtectionState state,
    bool hasConfirmedMultipleAttempts,
    ProtoMethodIdentity? defaultPolicyMethod = null
)
{
    // State describes potential RPC idempotency after the effective attempt count is resolved.
    public ProtectionState State { get; } = state;

    public bool HasConfirmedMultipleAttempts { get; } = hasConfirmedMultipleAttempts;
    public ProtoMethodIdentity? DefaultPolicyMethod { get; } = defaultPolicyMethod;

    public static RetrySafety Unknown => default;
}
