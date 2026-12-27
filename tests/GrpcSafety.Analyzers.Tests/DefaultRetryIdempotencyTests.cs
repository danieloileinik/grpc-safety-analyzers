using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class DefaultRetryIdempotencyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultPolicyReportsAtKnownRpcAlongsideMissingDeadline(bool hedging)
    {
        // Arrange
        var config = RetryCallSource.DefaultMethod(
            hedging ? RetryTestSource.Hedging : RetryTestSource.Retry
        );
        var test = CreateTest(
            $"{{|#0:{RetryCallSource.Client("{|#1:" + config + "|}")}.SayHello(new HelloRequest())|}};"
        );
        test.ExpectedDiagnostics.Add(
            RetryTestSource.Warning(hedging: hedging).WithLocation(0).WithLocation(1)
        );
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.RetryWithoutDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task DefaultPolicyHonorsContractNamingAndMethodOverrides()
    {
        // Arrange
        var disabled =
            "new MethodConfig { Names = { new MethodName { Service = \"safety.testing.Greeter\", Method = \"SayHello\" } } }";
        var config = RetryCallSource.DefaultMethod() + ", " + disabled;
        var test = CreateTest(
            $$"""
            var client = {{RetryCallSource.Client(config)}};
            var deadline = DateTime.UtcNow.AddSeconds(5);
            client.SayHello(new HelloRequest(), deadline: deadline);
            client.ReadHello(new HelloRequest(), deadline: deadline);
            using var stream = client.ListHello(new HelloRequest(), deadline: deadline);
            """
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task DefaultPolicyReportsForLiteralCallInvokerMethod()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = RetryCallSource.Wrap(
                $$"""
                var requestMarshaller = Marshallers.Create<HelloRequest>(_ => new byte[0], _ => new HelloRequest());
                var replyMarshaller = Marshallers.Create<HelloReply>(_ => new byte[0], _ => new HelloReply());
                var method = new Method<HelloRequest, HelloReply>(MethodType.Unary, "billing.Billing", "ChargeCard", requestMarshaller, replyMarshaller);
                var channel = GrpcChannel.ForAddress("https://localhost", {{RetryCallSource.Options(
                    "{|#1:" + RetryCallSource.DefaultMethod() + "|}"
                )}});
                var invoker = channel.CreateCallInvoker();
                {|#0:invoker.BlockingUnaryCall(method, null, new CallOptions(deadline: DateTime.UtcNow.AddSeconds(5)), new HelloRequest())|};
                """
            ),
        };
        test.ExpectedDiagnostics.Add(
            RetryTestSource
                .Warning(
                    "billing.Billing/ChargeCard",
                    "the RPC name suggests a write and idempotency is undeclared"
                )
                .WithLocation(0)
                .WithLocation(1)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static GrpcAnalyzerTest CreateTest(string body)
    {
        var test = new GrpcAnalyzerTest { TestCode = RetryCallSource.Wrap(body) };
        test.AddGeneratedClientSource();
        test.TestState.AdditionalFiles.Add(("contract.proto", RetryTestSource.Proto));
        return test;
    }
}
