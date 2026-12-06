using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Semantics;

internal readonly struct CallArguments(
    CallArgument? deadline,
    CallArgument? cancellationToken,
    bool hasKnownAbsentPropagationToken,
    IOperation? options = null
)
{
    public CallArgument? Deadline { get; } = deadline;
    public CallArgument? CancellationToken { get; } = cancellationToken;
    public bool HasKnownAbsentPropagationToken { get; } = hasKnownAbsentPropagationToken;
    public IOperation? Options { get; } = options;
}

// An unresolved argument has no CallArgument. A resolved argument can be omitted.
internal readonly struct CallArgument(IOperation? value)
{
    public IOperation? Value { get; } = value;
}
