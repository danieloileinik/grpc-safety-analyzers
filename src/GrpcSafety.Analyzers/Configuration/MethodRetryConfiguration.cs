using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Configuration;

internal sealed class MethodRetryConfiguration(
    Location location,
    ImmutableArray<MethodNamePattern> names,
    int? attempts,
    bool isHedging
)
{
    public Location Location { get; } = location;
    public ImmutableArray<MethodNamePattern> Names { get; } = names;
    public bool IsHedging { get; } = isHedging;

    public int? EffectiveAttempts(int? channelLimit) =>
        attempts is { } count ? Math.Min(count, channelLimit ?? int.MaxValue) : null;
}
