using System.Linq;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class GrpcSymbols(Compilation compilation)
{
    public Compilation Compilation { get; } = compilation;
    public LocalValueResolver Locals { get; } = new(compilation);
    public INamedTypeSymbol? ServerCallContext { get; } =
        compilation.GetTypeByMetadataName("Grpc.Core.ServerCallContext");
    public INamedTypeSymbol? DateTimeOffset { get; } =
        compilation.GetTypeByMetadataName("System.DateTimeOffset");
    public INamedTypeSymbol? TimeProvider { get; } =
        compilation.GetTypeByMetadataName("System.TimeProvider");
    public INamedTypeSymbol? TimeSpan { get; } =
        compilation.GetTypeByMetadataName("System.TimeSpan");
    public INamedTypeSymbol? Expression { get; } =
        compilation.GetTypeByMetadataName("System.Linq.Expressions.Expression`1");
    public INamedTypeSymbol? HttpClientHandler { get; } =
        compilation.GetTypeByMetadataName("System.Net.Http.HttpClientHandler");
    public INamedTypeSymbol? SocketsHttpHandler { get; } =
        compilation.GetTypeByMetadataName("System.Net.Http.SocketsHttpHandler");
    public INamedTypeSymbol? ClientBase { get; } =
        compilation.GetTypeByMetadataName("Grpc.Core.ClientBase`1");
    public INamedTypeSymbol? CallInvoker { get; } =
        compilation.GetTypeByMetadataName("Grpc.Core.CallInvoker");
    public INamedTypeSymbol? CallOptions { get; } =
        compilation.GetTypeByMetadataName("Grpc.Core.CallOptions");
    public INamedTypeSymbol? CancellationToken { get; } =
        compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
    public INamedTypeSymbol? Method { get; } =
        compilation.GetTypeByMetadataName("Grpc.Core.Method`2");
    public INamedTypeSymbol? AsyncUnaryCall { get; } =
        compilation.GetTypeByMetadataName("Grpc.Core.AsyncUnaryCall`1");
    public INamedTypeSymbol? AsyncServerStreamingCall { get; } =
        compilation.GetTypeByMetadataName("Grpc.Core.AsyncServerStreamingCall`1");
    public INamedTypeSymbol? AsyncClientStreamingCall { get; } =
        compilation.GetTypeByMetadataName("Grpc.Core.AsyncClientStreamingCall`2");
    public INamedTypeSymbol? AsyncDuplexStreamingCall { get; } =
        compilation.GetTypeByMetadataName("Grpc.Core.AsyncDuplexStreamingCall`2");
    public INamedTypeSymbol? AsyncEnumerable { get; } =
        compilation.GetTypeByMetadataName("System.Collections.Generic.IAsyncEnumerable`1");
    public INamedTypeSymbol? CallContext { get; } =
        compilation.GetTypeByMetadataName("ProtoBuf.Grpc.CallContext");
    public INamedTypeSymbol? ChannelBase { get; } =
        compilation.GetTypeByMetadataName("Grpc.Core.ChannelBase");
    public INamedTypeSymbol? Channel { get; } =
        compilation.GetTypeByMetadataName("Grpc.Net.Client.GrpcChannel");
    public INamedTypeSymbol? ChannelOptions { get; } =
        compilation.GetTypeByMetadataName("Grpc.Net.Client.GrpcChannelOptions");

    private INamedTypeSymbol? ServiceContractAttribute { get; } =
        compilation.GetTypeByMetadataName("System.ServiceModel.ServiceContractAttribute");
    private INamedTypeSymbol? CodeFirstServiceAttribute { get; } =
        compilation.GetTypeByMetadataName("ProtoBuf.Grpc.Configuration.ServiceAttribute");
    private INamedTypeSymbol? GeneratedCodeAttribute { get; } =
        compilation.GetTypeByMetadataName("System.CodeDom.Compiler.GeneratedCodeAttribute");

    public bool IsAvailable =>
        ClientBase is not null && CallInvoker is not null && CallOptions is not null;

    public static bool Is(ITypeSymbol? type, ITypeSymbol? expected)
    {
        return expected is not null
            && SymbolEqualityComparer.Default.Equals(type?.OriginalDefinition, expected);
    }

    public bool IsStreaming(IMethodSymbol method) =>
        Is(method.ReturnType, AsyncServerStreamingCall)
        || Is(method.ReturnType, AsyncClientStreamingCall)
        || Is(method.ReturnType, AsyncDuplexStreamingCall)
        || Is(method.ReturnType, AsyncEnumerable)
        || method.Parameters.Any(parameter => Is(parameter.Type, AsyncEnumerable));

    // Code-first contracts are interfaces, so the attribute is the only evidence of an RPC.
    public bool IsCodeFirstService(ITypeSymbol? type) =>
        type is { TypeKind: TypeKind.Interface }
        && type.GetAttributes()
            .Any(attribute =>
                Is(attribute.AttributeClass, ServiceContractAttribute)
                || Is(attribute.AttributeClass, CodeFirstServiceAttribute)
            );

    public bool HasGeneratorAttribute(ISymbol symbol)
    {
        return symbol
            .GetAttributes()
            .Any(attribute =>
                Is(attribute.AttributeClass, GeneratedCodeAttribute)
                && attribute.ConstructorArguments.Length > 0
                && attribute.ConstructorArguments[0].Value is "grpc_csharp_plugin"
            );
    }

    public static bool DerivesFrom(INamedTypeSymbol? type, INamedTypeSymbol? expected)
    {
        for (var current = type; current is not null; current = current.BaseType)
            if (Is(current, expected))
                return true;

        return false;
    }

    public static bool IsNullableDateTime(ITypeSymbol? type)
    {
        return type
                is INamedTypeSymbol
                {
                    OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
                    TypeArguments.Length: 1
                } nullable
            && nullable.TypeArguments[0].SpecialType is SpecialType.System_DateTime;
    }
}
