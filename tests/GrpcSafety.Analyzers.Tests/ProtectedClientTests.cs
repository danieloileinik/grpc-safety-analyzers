using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class ProtectedClientTests
{
    private const string Strict = "\ngrpc_safety.strict = true";

    [Theory]
    [InlineData("GreeterClient")]
    [InlineData("Greeter.GreeterClient")]
    [InlineData("Billing.BillingClient, GrpcSafety.Analyzers.Tests.Fixtures.Greeter.GreeterClient")]
    [InlineData("GreeterClient", Strict)]
    public async Task ListedClientHasADeadline(string setting, string extra = "")
    {
        // Arrange
        var test = CreateTest("client.SayHelloAsync(request);");
        test.Configure($"grpc_safety.protected_clients = {setting}{extra}");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("Greeter")]
    [InlineData("Other.GreeterClient")]
    [InlineData("greeterclient")]
    public async Task OtherNamesDoNotMatch(string setting)
    {
        // Arrange
        var test = CreateTest("{|#0:client.SayHelloAsync(request)|};");
        test.Configure($"grpc_safety.protected_clients = {setting}{Strict}");
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.MissingDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task ExplicitMistakeIsStillReported()
    {
        // Arrange
        var test = CreateTest(
            "client.SayHelloAsync(request, deadline: {|#0:DateTime.Now.AddSeconds(5)|});"
        );
        test.Configure("grpc_safety.protected_clients = GreeterClient");
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.InvalidDeadlineKind).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("ICatalog", false)]
    [InlineData("IOther", true)]
    public async Task SettingCoversCodeFirstClients(string setting, bool reports)
    {
        // Arrange
        var call = "catalog.GetAsync(request)";
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using System.Threading.Tasks;
                using Grpc.Net.Client;
                using GrpcSafety.Analyzers.Tests.Fixtures;
                using ProtoBuf.Grpc;
                using ProtoBuf.Grpc.Client;

                [ProtoBuf.Grpc.Configuration.Service]
                public interface ICatalog
                {
                    Task<HelloReply> GetAsync(HelloRequest request, CallContext context = default);
                }

                public static class Caller
                {
                    public static async Task RunAsync(HelloRequest request)
                    {
                        var catalog = GrpcChannel.ForAddress("https://localhost").CreateGrpcService<ICatalog>();
                        await {{(reports ? "{|#0:" + call + "|}" : call)}};
                    }
                }
                """,
        };
        test.AddCodeFirstReferences();
        test.Configure($"grpc_safety.protected_clients = {setting}");
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.MissingDeadline).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static GrpcAnalyzerTest CreateTest(string body)
    {
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using System;
                using GrpcSafety.Analyzers.Tests.Fixtures;

                public sealed class Caller(Greeter.GreeterClient client)
                {
                    public void Run(HelloRequest request)
                    {
                        {{body}}
                    }
                }
                """,
        };
        test.DisabledDiagnostics.Remove(DiagnosticIds.UnresolvedClientSetup);
        return test;
    }
}
