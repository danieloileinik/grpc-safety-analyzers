using GrpcSafety.Analyzers.Analysis;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Semantics;

internal readonly struct DeadlineEvidence(
    ProtectionState protection,
    (DiagnosticDescriptor Rule, Location Location)? problem = null
)
{
    public ProtectionState Protection { get; } = protection;
    public (DiagnosticDescriptor Rule, Location Location)? Problem { get; } = problem;
}
