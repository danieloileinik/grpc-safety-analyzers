namespace GrpcSafety.Analyzers.Analysis;

// Describes how the method that starts a streaming call uses it.
internal sealed class StreamUsage
{
    // Another owner can dispose or complete the call.
    public bool Escapes { get; set; }
    public bool IsDisposed { get; set; }
    public bool MayBeCompleted { get; set; }
    public bool AwaitsResponse { get; set; }
}
