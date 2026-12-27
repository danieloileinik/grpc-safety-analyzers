using GrpcSafety.Analyzers.Analysis;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Semantics;

internal readonly struct DeadlineEvidence(
    ProtectionState protection,
    (DiagnosticDescriptor Rule, Location Location)? problem = null,
    Location? unboundedChild = null
)
{
    public ProtectionState Protection { get; } = protection;
    public (DiagnosticDescriptor Rule, Location Location)? Problem { get; } = problem;

    // The deadline of a child call that does not take the parent deadline into account.
    public Location? UnboundedChild { get; } = unboundedChild;
}
