using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers;

internal static class DiagnosticDescriptors
{
    private const string Category = "GrpcSafety";
    private const string HelpLink = "https://github.com/danieloileinik/grpc-safety-analyzers#rules";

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

    public static readonly DiagnosticDescriptor ReusedDeadline = Create(
        DiagnosticIds.ReusedDeadline,
        "gRPC deadline is computed once and reused",
        "Compute the deadline for each gRPC call",
        "A deadline is an absolute time. A value stored in a static member or before an endless loop expires, and every later call fails."
    );

    public static readonly DiagnosticDescriptor BlockingCall = Create(
        DiagnosticIds.BlockingCall,
        "Blocking gRPC call in an async function",
        "Await '{0}' instead of blocking the thread",
        "A blocking unary call holds a thread pool thread until the server replies."
    );

    public static readonly DiagnosticDescriptor UnboundedChildDeadline = Create(
        DiagnosticIds.UnboundedChildDeadline,
        "Child gRPC deadline ignores the parent deadline",
        "This deadline can outlive the parent RPC",
        "Use the earlier of the parent deadline and the timeout of the call, so downstream services see the remaining time.",
        DiagnosticSeverity.Info
    );

    public static readonly DiagnosticDescriptor UnresolvedClientSetup = Create(
        DiagnosticIds.UnresolvedClientSetup,
        "gRPC client setup is not analyzed",
        "This call has no deadline, and its client setup is not analyzed because {0}",
        "The client may add a deadline in a way that the analyzer cannot verify, so missing protection is not reported.",
        DiagnosticSeverity.Info
    );

    public static readonly DiagnosticDescriptor InvalidRetryPolicy = Create(
        DiagnosticIds.InvalidRetryPolicy,
        "gRPC rejects the retry configuration",
        "gRPC rejects this configuration because {0}",
        "An invalid policy throws InvalidOperationException at the first matching call. A repeated selector throws when the channel is created."
    );

    public static readonly DiagnosticDescriptor NamelessMethodConfig = Create(
        DiagnosticIds.NamelessMethodConfig,
        "gRPC method configuration has no names",
        "Add a MethodName, because a policy without names never applies",
        "A MethodConfig applies only to the RPCs in its Names collection. Use MethodName.Default to cover every RPC."
    );

    public static readonly DiagnosticDescriptor UnreachableCancellationHandler = Create(
        DiagnosticIds.UnreachableCancellationHandler,
        "Cancellation handler never catches gRPC errors",
        "gRPC reports cancellation as RpcException, so this handler does not run",
        "A cancelled or expired call throws RpcException unless GrpcChannelOptions.ThrowOperationCanceledOnCancellation is set."
    );

    public static readonly DiagnosticDescriptor UnforwardedCancellation = Create(
        DiagnosticIds.UnforwardedCancellation,
        "RPC cancellation is not forwarded",
        "Pass the parent RPC cancellation token to '{0}'",
        "Work without the token of the parent RPC continues after the caller has cancelled the call or its deadline has expired.",
        DiagnosticSeverity.Info
    );

    public static readonly DiagnosticDescriptor UndisposedStream = Create(
        DiagnosticIds.UndisposedStream,
        "Streaming gRPC call is not disposed",
        "Dispose this streaming call to stop the server when the client stops reading",
        "A server keeps streaming until the call completes or the client disposes it."
    );

    public static readonly DiagnosticDescriptor IncompleteRequestStream = Create(
        DiagnosticIds.IncompleteRequestStream,
        "Client stream is never completed",
        "Call 'CompleteAsync' on the request stream before awaiting the response",
        "The server waits for more messages until the client completes the request stream, so the response never arrives."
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
        ReusedDeadline,
        BlockingCall,
        UnboundedChildDeadline,
        UnresolvedClientSetup,
        InvalidRetryPolicy,
        NamelessMethodConfig,
        UnreachableCancellationHandler,
        UnforwardedCancellation,
        UndisposedStream,
        IncompleteRequestStream,
    ];

    private static DiagnosticDescriptor Create(
        string id,
        string title,
        string message,
        string description,
        DiagnosticSeverity severity = DiagnosticSeverity.Warning
    )
    {
        return new DiagnosticDescriptor(
            id,
            title,
            message,
            Category,
            severity,
            true,
            description,
            HelpLink
        );
    }
}
