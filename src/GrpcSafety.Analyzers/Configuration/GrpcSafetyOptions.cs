using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace GrpcSafety.Analyzers.Configuration;

internal readonly struct GrpcSafetyOptions(bool strict, bool requireExplicitIdempotency = false)
{
    public bool Strict { get; } = strict;
    public bool RequireExplicitIdempotency { get; } = requireExplicitIdempotency;

    public static GrpcSafetyOptions Read(AnalyzerConfigOptionsProvider provider, SyntaxTree tree)
    {
        var options = provider.GetOptions(tree);

        bool Enabled(string key) =>
            (
                options.TryGetValue(key, out var value)
                || provider.GlobalOptions.TryGetValue(key, out value)
            )
            && bool.TryParse(value, out var enabled)
            && enabled;

        return new GrpcSafetyOptions(
            Enabled("grpc_safety.strict"),
            Enabled("grpc_safety.require_explicit_idempotency")
        );
    }
}
