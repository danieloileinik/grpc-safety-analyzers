using System.Linq;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class GrpcSymbols(Compilation compilation)
{
    public Compilation Compilation { get; } = compilation;

    public INamedTypeSymbol? ServerCallContext { get; } =
        compilation.GetTypeByMetadataName("Grpc.Core.ServerCallContext");

    public INamedTypeSymbol? TimeSpan { get; } =
        compilation.GetTypeByMetadataName("System.TimeSpan");

    public INamedTypeSymbol? Uri { get; } = compilation.GetTypeByMetadataName("System.Uri");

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

    public INamedTypeSymbol? Channel { get; } =
        compilation.GetTypeByMetadataName("Grpc.Net.Client.GrpcChannel");

    public INamedTypeSymbol? ChannelOptions { get; } =
        compilation.GetTypeByMetadataName("Grpc.Net.Client.GrpcChannelOptions");

    private INamedTypeSymbol? GeneratedCodeAttribute { get; } =
        compilation.GetTypeByMetadataName("System.CodeDom.Compiler.GeneratedCodeAttribute");

    public bool IsAvailable =>
        ClientBase is not null && CallInvoker is not null && CallOptions is not null;

    public static bool Is(ITypeSymbol? type, ITypeSymbol? expected)
    {
        return expected is not null
            && SymbolEqualityComparer.Default.Equals(type?.OriginalDefinition, expected);
    }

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
