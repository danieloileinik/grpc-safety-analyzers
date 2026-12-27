using System.Threading;
using GrpcSafety.Analyzers.Analysis;

namespace GrpcSafety.Analyzers.Protobuf;

internal interface IProtoContractResolver
{
    (ProtectionState State, string? Reason) ResolveIdempotency(
        ProtoMethodIdentity method,
        bool requireExplicit,
        CancellationToken cancellationToken
    );

    ProtoService? FindService(string fullName, CancellationToken cancellationToken);

    (string FullName, ProtoService Service)? FindClientService(
        string csharpNamespace,
        string serviceName,
        CancellationToken cancellationToken
    );
}
