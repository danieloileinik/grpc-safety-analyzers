using GrpcSafety.Analyzers.Analysis;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Semantics;

internal readonly struct DeadlineEvidence(ProtectionState protection, Location? invalidKind = null)
{
    public ProtectionState Protection { get; } = protection;
    public Location? InvalidKind { get; } = invalidKind;
}
