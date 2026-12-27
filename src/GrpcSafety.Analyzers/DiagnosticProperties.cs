namespace GrpcSafety.Analyzers;

internal static class DiagnosticProperties
{
    public const string ParentContextPosition = nameof(ParentContextPosition);
    public const string DeadlineSeconds = nameof(DeadlineSeconds);
    public const string TokenParameter = nameof(TokenParameter);
    public const string AwaitableMethod = nameof(AwaitableMethod);
    public const string Selector = nameof(Selector);
    public const string RequestedAttempts = nameof(RequestedAttempts);
    public const string AllowedAttempts = nameof(AllowedAttempts);
}
