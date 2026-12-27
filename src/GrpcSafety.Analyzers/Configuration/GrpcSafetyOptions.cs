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
    int deadlineSeconds = GrpcSafetyOptions.DefaultDeadlineSeconds,
    ImmutableArray<string> deadlineInterceptors = default,
    ImmutableArray<string> protectedClients = default
)
{
    private const int DefaultDeadlineSeconds = 30;

    private readonly ImmutableArray<string> _safeMethodPrefixes = safeMethodPrefixes;
    private readonly ImmutableArray<string> _deadlineInterceptors = deadlineInterceptors;
    private readonly ImmutableArray<string> _protectedClients = protectedClients;

    public bool Strict { get; } = strict;
    public bool RequireExplicitIdempotency { get; } = requireExplicitIdempotency;
    public bool RequireStreamingDeadline { get; } = requireStreamingDeadline;

    // Only the code fix that inserts a new deadline uses this value.
    public int DeadlineSeconds { get; } = deadlineSeconds;

    // The default instance has no prefix array.
    public ImmutableArray<string> SafeMethodPrefixes =>
        _safeMethodPrefixes.IsDefault ? [] : _safeMethodPrefixes;

    // The setup of such a client adds a deadline, but another project contains it.
    public bool IsProtectedClient(ITypeSymbol? client) =>
        client is not null && IsListed(client, _protectedClients);

    // An interceptor that derives from a listed one adds the same deadline.
    public bool IsDeadlineInterceptor(ITypeSymbol interceptor)
    {
        for (var type = interceptor; type is not null; type = type.BaseType)
            if (IsListed(type, _deadlineInterceptors))
                return true;

        return false;
    }

    // A name can be short, such as Greeter.GreeterClient, or include the namespace.
    private static bool IsListed(ITypeSymbol type, ImmutableArray<string> names)
    {
        if (names.IsDefaultOrEmpty)
            return false;

        var fullName = "." + type.ToDisplayString();
        return names.Any(name => fullName.EndsWith("." + name, StringComparison.Ordinal));
    }

    public static GrpcSafetyOptions Read(AnalyzerConfigOptionsProvider provider, SyntaxTree tree)
    {
        var options = provider.GetOptions(tree);

        return new GrpcSafetyOptions(
            Enabled("grpc_safety.strict", false),
            Enabled("grpc_safety.require_explicit_idempotency", false),
            Enabled("grpc_safety.require_streaming_deadline", true),
            List("grpc_safety.safe_method_prefixes"),
            int.TryParse(
                Value("grpc_safety.deadline_seconds"),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var seconds
            )
            && seconds > 0
                ? seconds
                : DefaultDeadlineSeconds,
            List("grpc_safety.deadline_interceptors"),
            List("grpc_safety.protected_clients")
        );

        string? Value(string key) =>
            options.TryGetValue(key, out var value)
            || provider.GlobalOptions.TryGetValue(key, out value)
                ? value
                : null;

        ImmutableArray<string> List(string key) =>
            Value(key) is { } value
                ? [.. value.Split(',').Select(item => item.Trim()).Where(item => item.Length > 0)]
                : [];

        bool Enabled(string key, bool fallback) =>
            bool.TryParse(Value(key), out var enabled) ? enabled : fallback;
    }
}
