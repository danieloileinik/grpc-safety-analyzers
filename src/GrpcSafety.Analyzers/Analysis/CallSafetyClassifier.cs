namespace GrpcSafety.Analyzers.Analysis;

internal static class CallSafetyClassifier
{
    public static CallSafetyClassification Classify(
        ProtectionState explicitDeadline,
        ProtectionState inheritedDeadline,
        bool inRpcHandler,
        RetrySafety retry
    )
    {
        var deadline = (explicitDeadline, inheritedDeadline) switch
        {
            (ProtectionState.Protected, _) or (_, ProtectionState.Protected) =>
                ProtectionState.Protected,
            (ProtectionState.Unprotected, ProtectionState.Unprotected) =>
                ProtectionState.Unprotected,
            _ => ProtectionState.Unknown,
        };

        var deadlinePropagation =
            inRpcHandler || deadline is ProtectionState.Protected
                ? deadline
                : ProtectionState.Unknown;

        var diagnostic = (
            deadlinePropagation,
            deadline,
            retry.HasConfirmedMultipleAttempts
        ) switch
        {
            (ProtectionState.Unprotected, _, _) =>
                DiagnosticDescriptors.MissingDeadlinePropagation,
            (_, ProtectionState.Unprotected, true) =>
                DiagnosticDescriptors.RetryWithoutDeadline,
            (_, ProtectionState.Unprotected, _) => DiagnosticDescriptors.MissingDeadline,
            _ => null,
        };

        return new CallSafetyClassification(
            deadline,
            deadlinePropagation,
            retry.State,
            diagnostic
        );
    }
}
