using System;

namespace GrpcSafety.Analyzers.Analysis;

internal static class RpcIdempotencyClassifier
{
    public static (ProtectionState State, string? Reason) Classify(
        string method,
        ProtectionState? declaration,
        bool requireExplicit
    )
    {
        return declaration switch
        {
            ProtectionState.Protected => (ProtectionState.Protected, null),
            ProtectionState.Unprotected => (
                ProtectionState.Unprotected,
                "the contract declares IDEMPOTENCY_UNKNOWN"
            ),
            ProtectionState.Unknown => (
                ProtectionState.Unknown,
                "the idempotency declaration is ambiguous or unsupported"
            ),
            _ when requireExplicit => (
                ProtectionState.Unknown,
                "an explicit idempotency declaration is required"
            ),
            _ when StartsWith("Get") || StartsWith("List") || StartsWith("Find") => (
                ProtectionState.Protected,
                null
            ),
            _ when StartsWith("Create")
                    || StartsWith("Delete")
                    || StartsWith("Increment")
                    || StartsWith("Charge")
                    || StartsWith("Append") => (
                ProtectionState.Unprotected,
                "the RPC name suggests a write and idempotency is undeclared"
            ),
            _ => (ProtectionState.Unknown, "RPC idempotency is undeclared"),
        };

        // Match whole words, so ListenForEvents is not treated as a List operation.
        bool StartsWith(string prefix) =>
            method.StartsWith(prefix, StringComparison.Ordinal)
            && (method.Length == prefix.Length || !char.IsLower(method[prefix.Length]));
    }
}
