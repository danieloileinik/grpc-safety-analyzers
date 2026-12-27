using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Analysis;

internal static class CallSafetyClassifier
{
    public static CallSafetyClassification Classify(
        ProtectionState explicitDeadline,
        ProtectionState inheritedDeadline,
        bool inRpcHandler,
        RetrySafety retry,
        bool missingCancellation = false,
        (DiagnosticDescriptor Rule, Location Location)? deadlineProblem = null,
        int? parentContextPosition = null,
        Location? unboundedChildDeadline = null,
        string? obstacle = null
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

        // Fix a rejected or expired deadline before reporting other missing protections.
        var diagnostic =
            deadlineProblem?.Rule
            ?? (
                deadlinePropagation,
                missingCancellation,
                deadline,
                retry.HasConfirmedMultipleAttempts
            ) switch
            {
                (ProtectionState.Unprotected, _, _, _) =>
                    DiagnosticDescriptors.MissingDeadlinePropagation,
                (_, true, _, _) => DiagnosticDescriptors.MissingCancellationPropagation,
                (_, _, ProtectionState.Unprotected, true) =>
                    DiagnosticDescriptors.RetryWithoutDeadline,
                (_, _, ProtectionState.Unprotected, _) => DiagnosticDescriptors.MissingDeadline,
                _ when unboundedChildDeadline is not null =>
                    DiagnosticDescriptors.UnboundedChildDeadline,
                _ when obstacle is not null
                        && explicitDeadline is ProtectionState.Unprotected
                        && deadline is not ProtectionState.Protected =>
                    DiagnosticDescriptors.UnresolvedClientSetup,
                _ => null,
            };

        return new CallSafetyClassification(
            deadline,
            deadlinePropagation,
            retry.State,
            diagnostic,
            deadlineProblem?.Location
                ?? (
                    diagnostic == DiagnosticDescriptors.UnboundedChildDeadline
                        ? unboundedChildDeadline
                        : null
                ),
            parentContextPosition,
            retry.RetryIssue,
            obstacle
        );
    }
}
