namespace GrpcSafety.Analyzers;

internal static class DiagnosticIds
{
    public const string MissingDeadline = "GRPC001";
    public const string MissingDeadlinePropagation = "GRPC002";
    public const string UndeclaredIdempotency = "GRPC003";
    public const string RetryWithoutDeadline = "GRPC004";
    public const string MissingCancellationPropagation = "GRPC005";
    public const string InvalidDeadlineKind = "GRPC006";
    public const string IgnoredCallOptions = "GRPC007";
    public const string ExpiredDeadline = "GRPC008";
    public const string ShiftedParentDeadline = "GRPC009";
    public const string UnmatchedRetrySelector = "GRPC010";
    public const string CappedRetryAttempts = "GRPC011";
    public const string ReusedDeadline = "GRPC012";
    public const string BlockingCall = "GRPC013";
    public const string UnboundedChildDeadline = "GRPC014";
    public const string UnresolvedClientSetup = "GRPC015";
    public const string InvalidRetryPolicy = "GRPC016";
    public const string NamelessMethodConfig = "GRPC017";
    public const string UnreachableCancellationHandler = "GRPC018";
    public const string UnforwardedCancellation = "GRPC019";
    public const string UndisposedStream = "GRPC020";
    public const string IncompleteRequestStream = "GRPC021";
}
