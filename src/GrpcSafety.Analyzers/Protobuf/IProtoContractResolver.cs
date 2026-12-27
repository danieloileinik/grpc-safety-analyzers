using System.Threading;
using GrpcSafety.Analyzers.Analysis;
using GrpcSafety.Analyzers.Configuration;

namespace GrpcSafety.Analyzers.Protobuf;

internal interface IProtoContractResolver
{
    (ProtectionState State, string? Reason) ResolveIdempotency(
        ProtoMethodIdentity method,
        GrpcSafetyOptions options,
        CancellationToken cancellationToken
    );

    ProtoService? FindService(string fullName, CancellationToken cancellationToken);

    (string FullName, ProtoService Service)? FindClientService(
        string csharpNamespace,
        string serviceName,
        CancellationToken cancellationToken
    );
}
