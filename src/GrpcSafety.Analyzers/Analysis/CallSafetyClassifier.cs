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
        Location? invalidDeadline = null,
        int? parentContextPosition = null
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

        // Fix a rejected deadline before reporting missing protections on the same call.
        var diagnostic = (
            invalidDeadline,
            deadlinePropagation,
            missingCancellation,
            deadline,
            retry.HasConfirmedMultipleAttempts
        ) switch
        {
            (not null, _, _, _, _) => DiagnosticDescriptors.InvalidDeadlineKind,
            (_, ProtectionState.Unprotected, _, _, _) =>
                DiagnosticDescriptors.MissingDeadlinePropagation,
            (_, _, true, _, _) => DiagnosticDescriptors.MissingCancellationPropagation,
            (_, _, _, ProtectionState.Unprotected, true) =>
                DiagnosticDescriptors.RetryWithoutDeadline,
            (_, _, _, ProtectionState.Unprotected, _) => DiagnosticDescriptors.MissingDeadline,
            _ => null,
        };

        return new CallSafetyClassification(
            deadline,
            deadlinePropagation,
            retry.State,
            diagnostic,
            invalidDeadline,
            parentContextPosition,
            retry.DefaultPolicyMethod
        );
    }
}
