using GrpcSafety.Analyzers.Configuration;
using GrpcSafety.Analyzers.Protobuf;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Analysis;

internal readonly struct RetryIssue(
    ProtoMethodIdentity method,
    string reason,
    MethodRetryConfiguration policy,
    int attempts
)
{
    public Diagnostic CreateDiagnostic(Location? callSite = null)
    {
        return Diagnostic.Create(
            DiagnosticDescriptors.UndeclaredIdempotency,
            callSite ?? policy.Location,
            additionalLocations: callSite is null ? null : [policy.Location],
            messageArgs:
            [
                policy.IsHedging ? "Hedging" : "Retry",
                attempts,
                $"{method.Service}/{method.Method}",
                reason,
            ]
        );
    }
}
