using GrpcSafety.Analyzers.Analysis;

namespace GrpcSafety.Analyzers.Protobuf;

internal readonly struct ProtoMethod(
    string request,
    string response,
    bool clientStreaming,
    bool serverStreaming,
    ProtectionState? idempotency
)
{
    public string Request { get; } = request;
    public string Response { get; } = response;
    public bool ClientStreaming { get; } = clientStreaming;
    public bool ServerStreaming { get; } = serverStreaming;
    public ProtectionState? Idempotency { get; } = idempotency;
}
