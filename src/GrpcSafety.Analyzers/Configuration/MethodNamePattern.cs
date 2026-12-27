using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Configuration;

internal readonly struct MethodNamePattern(string? service, string? method, Location location)
{
    public string? Service { get; } = service;
    public string? Method { get; } = method;
    public Location Location { get; } = location;

    public override string ToString() =>
        Service is null ? "MethodName.Default"
        : Method is null ? Service
        : $"{Service}/{Method}";
}
