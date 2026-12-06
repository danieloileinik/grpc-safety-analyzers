using GrpcSafety.Analyzers.Protobuf;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Analysis;

internal readonly struct CallSafetyClassification(
    ProtectionState deadline,
    ProtectionState deadlinePropagation,
    ProtectionState retry,
    DiagnosticDescriptor? diagnostic,
    Location? diagnosticLocation,
    int? parentContextPosition,
    ProtoMethodIdentity? defaultPolicyMethod
)
{
    public ProtectionState Deadline { get; } = deadline;
    public ProtectionState DeadlinePropagation { get; } = deadlinePropagation;
    public ProtectionState Retry { get; } = retry;
    public DiagnosticDescriptor? Diagnostic { get; } = diagnostic;
    public Location? DiagnosticLocation { get; } = diagnosticLocation;
    public int? ParentContextPosition { get; } = parentContextPosition;
    public ProtoMethodIdentity? DefaultPolicyMethod { get; } = defaultPolicyMethod;
}
