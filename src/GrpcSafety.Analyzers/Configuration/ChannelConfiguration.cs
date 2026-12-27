using System.Collections.Immutable;

namespace GrpcSafety.Analyzers.Configuration;

internal sealed class ChannelConfiguration(
    ImmutableArray<MethodRetryConfiguration> methods,
    int? maxRetryAttempts,
    bool usesDefaultLimit,
    bool mayThrowOperationCanceled
)
{
    public ImmutableArray<MethodRetryConfiguration> Methods { get; } = methods;
    public int? MaxRetryAttempts { get; } = maxRetryAttempts;
    public bool UsesDefaultLimit { get; } = usesDefaultLimit;

    // Without this option, a cancelled call throws RpcException.
    public bool MayThrowOperationCanceled { get; } = mayThrowOperationCanceled;
}
