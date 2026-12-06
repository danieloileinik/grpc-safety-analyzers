using System;
using GrpcSafety.Analyzers.Analysis;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class CallSafetyClassifierTests
{
    [Theory]
    [InlineData("Unknown", "Unknown")]
    [InlineData("Unprotected", "Unknown")]
    [InlineData("Unknown", "Unprotected")]
    [InlineData("Protected", "Unknown")]
    [InlineData("Unknown", "Protected")]
    [InlineData("Unprotected", "Protected")]
    public void UnknownOrProtectedEvidenceDoesNotReport(
        string explicitDeadline,
        string inheritedDeadline
    )
    {
        // Arrange
        var deadline = Enum.Parse<ProtectionState>(explicitDeadline);
        var inherited = Enum.Parse<ProtectionState>(inheritedDeadline);

        // Act
        var classification = CallSafetyClassifier.Classify(
            deadline,
            inherited,
            false,
            RetrySafety.Unknown
        );

        // Assert
        Assert.Null(classification.Diagnostic);
    }

    [Fact]
    public void ConfirmedAbsenceReportsMissingDeadline()
    {
        // Arrange
        var deadline = ProtectionState.Unprotected;

        // Act
        var classification = CallSafetyClassifier.Classify(
            deadline,
            ProtectionState.Unprotected,
            false,
            RetrySafety.Unknown
        );

        // Assert
        Assert.Equal(ProtectionState.Unprotected, classification.Deadline);
        Assert.Equal(DiagnosticIds.MissingDeadline, classification.Diagnostic?.Id);
    }

    [Fact]
    public void DefaultEvidenceIsUnknown()
    {
        // Arrange
        var deadline = default(ProtectionState);
        var retry = default(RetrySafety);

        // Act
        var classification = CallSafetyClassifier.Classify(deadline, default, false, retry);

        // Assert
        Assert.Equal(ProtectionState.Unknown, classification.Deadline);
        Assert.Equal(ProtectionState.Unknown, classification.DeadlinePropagation);
        Assert.Equal(ProtectionState.Unknown, classification.Retry);
        Assert.Null(classification.Diagnostic);
    }
}
