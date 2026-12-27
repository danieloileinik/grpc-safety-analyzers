using System.Collections.Immutable;

namespace GrpcSafety.Analyzers.Configuration;

internal sealed class ChannelRetryConfiguration(
    ImmutableArray<MethodRetryConfiguration> methods,
    int? maxRetryAttempts,
    bool usesDefaultLimit
)
{
    public ImmutableArray<MethodRetryConfiguration> Methods { get; } = methods;
    public int? MaxRetryAttempts { get; } = maxRetryAttempts;
    public bool UsesDefaultLimit { get; } = usesDefaultLimit;
}
