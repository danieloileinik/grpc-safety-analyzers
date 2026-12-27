using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class ProjectReferenceTests
{
    private const string LibrarySource = """
        using Grpc.Core;
        using GrpcSafety.Analyzers.Tests.Fixtures;

        public sealed class Holder
        {
            public static readonly Method<HelloRequest, HelloReply> Method =
                new Method<HelloRequest, HelloReply>(MethodType.Unary, "safety.testing.Greeter", "SayHello", null, null);
            public readonly Greeter.GreeterClient Client;

            public Holder(Greeter.GreeterClient client)
            {
                Client = client;
            }
        }
        """;

    [Theory]
    [InlineData("default", "GRPC004")]
    [InlineData("specific", "GRPC001,GRPC003")]
    [InlineData("default", "GRPC003,GRPC004", true)]
    [InlineData("specific", "GRPC003,GRPC004", true)]
    [InlineData("method", "GRPC004")]
    [InlineData("field", "GRPC015")]
    public async Task SourceAndMetadataReferencesProduceTheSameDiagnostics(
        string scenario,
        string expected,
        bool includeContract = false
    )
    {
        // Arrange
        var test = new GrpcAnalyzerTest();
        var framework = await test.ReferenceAssemblies.ResolveAsync(
            LanguageNames.CSharp,
            CancellationToken.None
        );
        var references = framework.AddRange(test.TestState.AdditionalReferences);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var generated = File.ReadAllText(
                Path.Combine(AppContext.BaseDirectory, "GreeterGrpc.fixture.cs")
            )
            .Replace("namespace GrpcSafety.Analyzers.Tests.Fixtures", "namespace Contracts");
        var contracts = CSharpCompilation.Create(
            "Contracts",
            [
                CSharpSyntaxTree.ParseText(generated, path: "ClientGrpc.g.cs"),
                CSharpSyntaxTree.ParseText(LibrarySource, path: "Holder.cs"),
            ],
            references,
            options
        );
        using var image = new MemoryStream();
        var result = contracts.Emit(image);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        var body = scenario switch
        {
            "method" => $$"""
                GrpcChannel.ForAddress("https://localhost", {{RetryCallSource.Options()}})
                    .CreateCallInvoker().BlockingUnaryCall(Holder.Method, null, new CallOptions(), new HelloRequest());
                """,
            "field" => "holder.Client.SayHello(new HelloRequest());",
            _ => RetryCallSource
                .Client(scenario == "default" ? null : RetryTestSource.Method())
                .Replace("Greeter.GreeterClient", "Contracts.Greeter.GreeterClient")
                + ".SayHello(new HelloRequest());",
        };
        var tree = CSharpSyntaxTree.ParseText(RetryCallSource.Wrap(body, "Holder holder"));
        var analyzerOptions = new AnalyzerOptions(
            includeContract
                ?
                [
                    new ProtoAdditionalText(
                        "contracts.proto",
                        """
                        package safety.testing;
                        option csharp_namespace = "Contracts";
                        service Greeter { rpc SayHello (HelloRequest) returns (HelloReply); }
                        """
                    ),
                ]
                : []
        );

        async Task<string> AnalyzeAsync(MetadataReference reference)
        {
            var consumer = CSharpCompilation.Create(
                "Consumer",
                [tree],
                references.Add(reference),
                options
            );
            Assert.DoesNotContain(
                consumer.GetDiagnostics(),
                d => d.Severity == DiagnosticSeverity.Error
            );
            var diagnostics = await consumer
                .WithAnalyzers([new GrpcSafetyAnalyzer()], analyzerOptions)
                .GetAnalyzerDiagnosticsAsync();
            return string.Join(
                ",",
                diagnostics.Select(d => d.Id).OrderBy(id => id, StringComparer.Ordinal)
            );
        }

        // Act
        var binary = await AnalyzeAsync(MetadataReference.CreateFromImage(image.ToArray()));
        var project = await AnalyzeAsync(contracts.ToMetadataReference());

        // Assert
        Assert.Equal(expected, binary);
        Assert.Equal(binary, project);
    }
}
