using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace GrpcSafety.Analyzers.Configuration;

internal readonly struct GrpcSafetyOptions(
    bool strict,
    bool requireExplicitIdempotency = false,
    bool requireStreamingDeadline = true,
    ImmutableArray<string> safeMethodPrefixes = default,
    int deadlineSeconds = GrpcSafetyOptions.DefaultDeadlineSeconds
)
{
    private const int DefaultDeadlineSeconds = 30;

    private readonly ImmutableArray<string> _safeMethodPrefixes = safeMethodPrefixes;

    public bool Strict { get; } = strict;
    public bool RequireExplicitIdempotency { get; } = requireExplicitIdempotency;
    public bool RequireStreamingDeadline { get; } = requireStreamingDeadline;

    // Only the code fix that inserts a new deadline uses this value.
    public int DeadlineSeconds { get; } = deadlineSeconds;

    // The default instance has no prefix array.
    public ImmutableArray<string> SafeMethodPrefixes =>
        _safeMethodPrefixes.IsDefault ? [] : _safeMethodPrefixes;

    public static GrpcSafetyOptions Read(AnalyzerConfigOptionsProvider provider, SyntaxTree tree)
    {
        var options = provider.GetOptions(tree);

        return new GrpcSafetyOptions(
            Enabled("grpc_safety.strict", false),
            Enabled("grpc_safety.require_explicit_idempotency", false),
            Enabled("grpc_safety.require_streaming_deadline", true),
            Value("grpc_safety.safe_method_prefixes") is { } prefixes
                ?
                [
                    .. prefixes
                        .Split(',')
                        .Select(prefix => prefix.Trim())
                        .Where(prefix => prefix.Length > 0),
                ]
                : [],
            int.TryParse(
                Value("grpc_safety.deadline_seconds"),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var seconds
            )
            && seconds > 0
                ? seconds
                : DefaultDeadlineSeconds
        );

        string? Value(string key) =>
            options.TryGetValue(key, out var value)
            || provider.GlobalOptions.TryGetValue(key, out value)
                ? value
                : null;

        bool Enabled(string key, bool fallback) =>
            bool.TryParse(Value(key), out var enabled) ? enabled : fallback;
    }
}
