using System;
using System.IO;
using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class MetadataClientTests
{
    private static readonly string Contract = File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "TestSupport", "greeter.proto")
    );

    [Theory]
    [InlineData("SayHello(new HelloRequest())", "SayHello")]
    [InlineData("SayHelloAsync(new HelloRequest(), new CallOptions())", "SayHello")]
    [InlineData("ListHello(new HelloRequest())", "ListHello")]
    [InlineData("UploadHello()", "UploadHello")]
    [InlineData("StreamHello(new CallOptions())", "StreamHello")]
    public async Task DefaultPolicyUsesContractForGeneratedDll(string invocation, string method)
    {
        // Arrange
        var policy = "{|#1:" + RetryCallSource.DefaultMethod(RetryTestSource.Hedging) + "|}";
        var client = RetryCallSource.Client(policy, ", MaxRetryAttempts = 2");
        var test = CreateTest(client, invocation, Contract);
        test.Configure("grpc_safety.require_explicit_idempotency = true");
        test.ExpectedDiagnostics.Add(
            RetryTestSource
                .Warning(
                    "safety.testing.Greeter/" + method,
                    "an explicit idempotency declaration is required",
                    attempts: 2,
                    hedging: true
                )
                .WithLocation(0)
                .WithLocation(1)
        );
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.RetryWithoutDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("GrpcSafety.Analyzers.Tests.Fixtures", "Wrong.Namespace", false)]
    [InlineData("ReadHello (HelloRequest)", "ReadHello (OtherRequest)", false)]
    [InlineData("ReadHello (HelloRequest)", "ReadHello (stream HelloRequest)", false)]
    [InlineData("returns (HelloReply)", "returns (stream HelloReply)", false)]
    [InlineData("returns (HelloReply)", "returns (OtherReply)", false)]
    public async Task SpecificPolicyRequiresCompatibleContract(
        string? original,
        string? replacement,
        bool matches
    )
    {
        // Arrange
        var selector =
            "new MethodName { Service = \"safety.testing.Greeter\", Method = \"ReadHello\" }";
        var client = RetryCallSource.Client(RetryTestSource.Method(name: selector));
        var proto = original is null ? Contract : Contract.Replace(original, replacement);
        var test = CreateTest(client, "ReadHelloAsync(new HelloRequest())", proto);
        test.Configure("grpc_safety.require_explicit_idempotency = true");
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(
                matches
                    ? DiagnosticDescriptors.RetryWithoutDeadline
                    : DiagnosticDescriptors.MissingDeadline
            ).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task AmbiguousClientNameCannotEstablishRpcIdentity()
    {
        // Arrange
        var test = CreateTest(RetryCallSource.Client(), "SayHello(new HelloRequest())", Contract);
        test.TestState.AdditionalFiles.Add(
            ("other.proto", Contract.Replace("safety.testing", "safety.other"))
        );
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.RetryWithoutDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static GrpcAnalyzerTest CreateTest(string client, string invocation, string contract)
    {
        var test = new GrpcAnalyzerTest
        {
            TestCode = RetryCallSource.Wrap(
                $"var client = {client};\n{{|#0:client.{invocation}|}};"
            ),
        };
        test.TestState.AdditionalFiles.Add(("greeter.proto", contract));
        return test;
    }
}
