using System.Collections.Immutable;
using System.Linq;
using GrpcSafety.Analyzers.Analysis;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Configuration;

internal readonly struct ClientConfiguration(
    bool isRegistrationResolved,
    ProtectionState contextPropagation,
    ChannelConfiguration? channel = null,
    bool suppressContextNotFoundErrors = false,
    string? obstacle = null,
    ImmutableArray<ITypeSymbol> interceptors = default,
    bool addsDeadline = false
)
{
    public bool IsRegistrationResolved { get; } = isRegistrationResolved;
    public ProtectionState ContextPropagation { get; } = contextPropagation;
    public ChannelConfiguration? Channel { get; } = channel;
    public bool SuppressContextNotFoundErrors { get; } = suppressContextNotFoundErrors;

    // Explains why the setup of the client could not be read.
    public string? Obstacle { get; } = obstacle;

    public ImmutableArray<ITypeSymbol> Interceptors { get; } =
        interceptors.IsDefault ? [] : interceptors;

    // Every call gets a deadline from an interceptor named in the settings.
    public bool AddsDeadline { get; } = addsDeadline;

    // No setup was found. Strict mode treats such a client as unprotected.
    public static ClientConfiguration Unresolved(string obstacle) =>
        new(false, ProtectionState.Unknown, obstacle: obstacle);

    // A setup was found, but it can protect calls in a way that the analyzer cannot verify.
    public static ClientConfiguration Opaque(string obstacle) =>
        new(true, ProtectionState.Unknown, obstacle: obstacle);

    public ClientConfiguration Intercept(ImmutableArray<ITypeSymbol> interceptors) =>
        Obstacle is null
            ? new(
                IsRegistrationResolved,
                ContextPropagation,
                Channel,
                SuppressContextNotFoundErrors,
                interceptors: Interceptors.AddRange(interceptors)
            )
            : this;

    // Only the settings tell what an interceptor does.
    public ClientConfiguration Apply(GrpcSafetyOptions options)
    {
        if (Interceptors.IsEmpty)
            return this;

        var unknown = Interceptors.FirstOrDefault(type => !options.IsDeadlineInterceptor(type));
        if (!Interceptors.Any(options.IsDeadlineInterceptor))
            return Opaque($"the interceptor '{unknown!.Name}' may limit or change calls");

        // An interceptor can also forward the cancellation token of the parent call.
        return new(
            true,
            ContextPropagation is ProtectionState.Protected
                ? ProtectionState.Protected
                : ProtectionState.Unknown,
            unknown is null ? Channel : null,
            SuppressContextNotFoundErrors,
            addsDeadline: true
        );
    }
}
