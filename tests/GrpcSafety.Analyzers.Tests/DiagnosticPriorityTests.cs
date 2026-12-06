using GrpcSafety.Analyzers.Analysis;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class DiagnosticPriorityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeadlinePropagationViolationWinsOverDeadlineAndRetry(bool retries)
    {
        // Arrange
        var retry = new RetrySafety(ProtectionState.Unprotected, retries);

        // Act
        var classification = CallSafetyClassifier.Classify(
            ProtectionState.Unprotected,
            ProtectionState.Unprotected,
            true,
            retry,
            missingCancellation: true
        );

        // Assert
        Assert.Equal(DiagnosticIds.MissingDeadlinePropagation, classification.Diagnostic?.Id);
    }

    [Fact]
    public void RetryWithoutDeadlineWinsOverMissingDeadline()
    {
        // Arrange
        var retry = new RetrySafety(ProtectionState.Unknown, true);

        // Act
        var classification = CallSafetyClassifier.Classify(
            ProtectionState.Unprotected,
            ProtectionState.Unprotected,
            false,
            retry
        );

        // Assert
        Assert.Equal(DiagnosticIds.RetryWithoutDeadline, classification.Diagnostic?.Id);
    }

    [Fact]
    public void RetryViolationRequiresConfirmedMultipleAttempts()
    {
        // Arrange
        var retry = new RetrySafety(ProtectionState.Unprotected, false);

        // Act
        var classification = CallSafetyClassifier.Classify(
            ProtectionState.Protected,
            ProtectionState.Unknown,
            false,
            retry
        );

        // Assert
        Assert.Null(classification.Diagnostic);
    }

    [Fact]
    public void UnknownDeadlineDoesNotProveRetryWithoutOverallDeadline()
    {
        // Arrange
        var retry = new RetrySafety(ProtectionState.Unknown, true);

        // Act
        var classification = CallSafetyClassifier.Classify(
            ProtectionState.Unknown,
            ProtectionState.Unprotected,
            false,
            retry
        );

        // Assert
        Assert.Null(classification.Diagnostic);
    }

    [Fact]
    public void IdempotencyIsReportedOnConfigurationRatherThanCall()
    {
        // Arrange
        var retry = new RetrySafety(ProtectionState.Unprotected, true);

        // Act
        var classification = CallSafetyClassifier.Classify(
            ProtectionState.Protected,
            ProtectionState.Unknown,
            false,
            retry
        );

        // Assert
        Assert.Equal(ProtectionState.Unprotected, classification.Retry);
        Assert.Null(classification.Diagnostic);
    }

    [Fact]
    public void FiniteDeadlineSatisfiesDeadlinePropagationRequirement()
    {
        // Arrange
        var deadline = ProtectionState.Protected;

        // Act
        var classification = CallSafetyClassifier.Classify(
            deadline,
            ProtectionState.Unknown,
            true,
            RetrySafety.Unknown
        );

        // Assert
        Assert.Equal(ProtectionState.Protected, classification.DeadlinePropagation);
        Assert.Null(classification.Diagnostic);
    }
}
