using System.Threading;
using GrpcSafety.Analyzers.Analysis;
using GrpcSafety.Analyzers.Semantics;

namespace GrpcSafety.Analyzers.Configuration;

internal interface IRetryPolicyResolver
{
    // Resolve literal policies, MethodName matching, and the channel's MaxRetryAttempts cap.
    RetrySafety Resolve(
        GrpcCall call,
        ClientConfiguration configuration,
        GrpcSafetyOptions options,
        CancellationToken cancellationToken
    );
}
