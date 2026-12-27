using System.Collections.Immutable;

namespace GrpcSafety.Analyzers.Protobuf;

internal sealed class ProtoFile(
    bool isComplete,
    string? package,
    ImmutableArray<ProtoService> services,
    string? csharpNamespace = null
)
{
    public bool IsComplete { get; } = isComplete;
    public string? CSharpNamespace { get; } = csharpNamespace;
    public string? Package { get; } = package;
    public ImmutableArray<ProtoService> Services { get; } = services;

    public static ProtoFile Unknown => new(false, null, []);
}
