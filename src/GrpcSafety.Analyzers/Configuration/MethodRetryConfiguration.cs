using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Configuration;

internal sealed class MethodRetryConfiguration(
    Location location,
    ImmutableArray<MethodNamePattern> names,
    (int Count, Location Location)? attempts,
    bool isHedging
)
{
    public Location Location { get; } = location;
    public ImmutableArray<MethodNamePattern> Names { get; } = names;
    public (int Count, Location Location)? Attempts { get; } = attempts;
    public bool IsHedging { get; } = isHedging;

    public int? EffectiveAttempts(int? channelLimit) =>
        Attempts is { } requested ? Math.Min(requested.Count, channelLimit ?? int.MaxValue) : null;
}
