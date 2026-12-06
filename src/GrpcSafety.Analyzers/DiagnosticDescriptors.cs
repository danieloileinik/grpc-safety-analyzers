using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers;

internal static class DiagnosticDescriptors
{
    private const string Category = "GrpcSafety";
    private const string IdempotencyTitle = "gRPC retries may be unsafe";
    private const string IdempotencyDescription =
        "Retry or hedging may repeat an RPC whose name or proto declaration does not establish idempotency.";

    public static readonly DiagnosticDescriptor MissingDeadline = Create(
        DiagnosticIds.MissingDeadline,
        "gRPC call has no deadline",
        "Set a deadline for this gRPC call",
        "The call has no deadline and its resolved client configuration provides no central deadline mechanism."
    );

    public static readonly DiagnosticDescriptor MissingDeadlinePropagation = Create(
        DiagnosticIds.MissingDeadlinePropagation,
        "gRPC call does not inherit the parent deadline",
        "Propagate the parent RPC deadline or set a finite deadline",
        "A call inside an RPC handler must inherit the parent deadline or have its own finite deadline."
    );

    public static readonly DiagnosticDescriptor UndeclaredIdempotency = Create(
        DiagnosticIds.UndeclaredIdempotency,
        IdempotencyTitle,
        "Retry may be unsafe because RPC idempotency is not guaranteed.",
        IdempotencyDescription
    );

    public static readonly DiagnosticDescriptor UndeclaredIdempotencyAtCall = Create(
        DiagnosticIds.UndeclaredIdempotency,
        IdempotencyTitle,
        "Retry may be unsafe for RPC '{0}' because its idempotency is not guaranteed.",
        IdempotencyDescription
    );

    public static readonly DiagnosticDescriptor RetryWithoutDeadline = Create(
        DiagnosticIds.RetryWithoutDeadline,
        "gRPC retries have no overall deadline",
        "Set an overall deadline for this retried gRPC call",
        "A confirmed retry or hedging policy permits multiple attempts without a deadline bounding their total duration."
    );

    public static readonly DiagnosticDescriptor MissingCancellationPropagation = Create(
        DiagnosticIds.MissingCancellationPropagation,
        "gRPC call does not propagate parent cancellation",
        "Pass the parent RPC cancellation token to this gRPC call",
        "A child gRPC call without a cancellation token can keep running after its parent RPC was cancelled."
    );

    public static readonly DiagnosticDescriptor InvalidDeadlineKind = Create(
        DiagnosticIds.InvalidDeadlineKind,
        "gRPC deadline has an invalid DateTime.Kind",
        "Use a UTC DateTime for the gRPC deadline",
        "The gRPC client requires deadlines in UTC and accepts DateTime.MinValue and DateTime.MaxValue as special values."
    );

    public static ImmutableArray<DiagnosticDescriptor> All { get; } =
    [
        MissingDeadline,
        MissingDeadlinePropagation,
        UndeclaredIdempotency,
        UndeclaredIdempotencyAtCall,
        RetryWithoutDeadline,
        MissingCancellationPropagation,
        InvalidDeadlineKind,
    ];

    private static DiagnosticDescriptor Create(
        string id,
        string title,
        string message,
        string description
    )
    {
        return new DiagnosticDescriptor(
            id,
            title,
            message,
            Category,
            DiagnosticSeverity.Warning,
            true,
            description
        );
    }
}
