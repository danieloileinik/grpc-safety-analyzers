using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers;

internal static class DiagnosticDescriptors
{
    private const string Category = "GrpcSafety";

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
        "gRPC retries may be unsafe",
        "{0} allows up to {1} attempts for '{2}', but {3}",
        "Retry or hedging may repeat an RPC without confirmed idempotency."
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

    public static readonly DiagnosticDescriptor IgnoredCallOptions = Create(
        DiagnosticIds.IgnoredCallOptions,
        "Updated gRPC call options are discarded",
        "Use the CallOptions returned by '{0}'",
        "CallOptions.With methods return an updated copy. Ignoring the result leaves the original options unchanged."
    );

    public static readonly DiagnosticDescriptor ExpiredDeadline = Create(
        DiagnosticIds.ExpiredDeadline,
        "gRPC deadline has already expired",
        "Set a future UTC deadline for this gRPC call",
        "The supplied deadline is at or before the current time, so the call can fail before it reaches the server."
    );

    public static readonly DiagnosticDescriptor ShiftedParentDeadline = Create(
        DiagnosticIds.ShiftedParentDeadline,
        "Shifted parent deadline may be rejected",
        "Check that the parent RPC has a deadline before shifting it",
        "ServerCallContext.Deadline is DateTime.MaxValue when the caller sets no deadline. Shifting that value overflows or produces a non-UTC deadline that the gRPC client rejects."
    );

    public static readonly DiagnosticDescriptor UnmatchedRetrySelector = Create(
        DiagnosticIds.UnmatchedRetrySelector,
        "gRPC method selector matches no RPC",
        "The selector '{0}' matches no RPC in the known contracts{1}",
        "A MethodConfig applies only to the proto package, service and method it names. A mistyped selector is ignored without an error."
    );

    public static readonly DiagnosticDescriptor CappedRetryAttempts = Create(
        DiagnosticIds.CappedRetryAttempts,
        "gRPC attempts exceed the channel limit",
        "The policy requests {0} attempts, but the default channel limit is {1}",
        "GrpcChannelOptions.MaxRetryAttempts defaults to 5 and silently lowers larger policy values. Set the limit explicitly."
    );

    public static ImmutableArray<DiagnosticDescriptor> All { get; } =
    [
        MissingDeadline,
        MissingDeadlinePropagation,
        UndeclaredIdempotency,
        RetryWithoutDeadline,
        MissingCancellationPropagation,
        InvalidDeadlineKind,
        IgnoredCallOptions,
        ExpiredDeadline,
        ShiftedParentDeadline,
        UnmatchedRetrySelector,
        CappedRetryAttempts,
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
