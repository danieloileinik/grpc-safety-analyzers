using System;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Configuration;
using GrpcSafety.Analyzers.Tests.Fixtures;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class RetrySelectorTests
{
    private const string Proto = """
        syntax = "proto3";
        package safety.testing;
        option csharp_namespace = "Contracts.V1";
        service Greeter { rpc GetHello (Request) returns (Reply); }
        """;

    [Theory]
    [InlineData("safety.testing.Greeter", "GetHelo", null)]
    [InlineData("safety.testing.Greeter", "getHello", "safety.testing.Greeter/GetHello")]
    [InlineData("safety.testing.Greeter", "GetHelloAsync", "safety.testing.Greeter/GetHello")]
    [InlineData("Contracts.V1.Greeter", "GetHello", "safety.testing.Greeter/GetHello")]
    [InlineData("Greeter", "GetHello", "safety.testing.Greeter/GetHello")]
    [InlineData("Safety.Testing.Greeter", null, "safety.testing.Greeter")]
    public async Task MistypedSelectorNeverApplies(
        string service,
        string? method,
        string? suggestion
    )
    {
        // Arrange
        var test = CreateTest("{|#0:" + Selector(service, method) + "|}", Proto);
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.UnmatchedRetrySelector)
                .WithLocation(0)
                .WithArguments(
                    method is null ? service : $"{service}/{method}",
                    suggestion is null ? "" : $"; use '{suggestion}'"
                )
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("safety.testing.Greeter", "GetHello", Proto)]
    [InlineData("safety.testing.Greeter", null, Proto)]
    [InlineData("other.testing.Users", "GetUser", Proto)]
    [InlineData("other.testing.Greeter", "GetHello", Proto)]
    [InlineData("safety.testing.Greeter", "GetHelo", "package other; service Users { }")]
    [InlineData("other.testing.Users", "GetUser", "service {")]
    public async Task PossiblyValidSelectorDoesNotReport(
        string service,
        string? method,
        string proto
    )
    {
        // Arrange
        var test = CreateTest(Selector(service, method), proto);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task MistypedOverrideReportsWithoutAPolicy()
    {
        // Arrange
        var name = "{|#0:" + Selector("Contracts.V1.Greeter", "GetHello") + "|}";
        var test = new GrpcAnalyzerTest
        {
            TestCode = RetryTestSource.Wrap("new MethodConfig { Names = { " + name + " } }"),
        };
        test.TestState.AdditionalFiles.Add(("service.proto", Proto));
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.UnmatchedRetrySelector)
                .WithLocation(0)
                .WithArguments(
                    "Contracts.V1.Greeter/GetHello",
                    "; use 'safety.testing.Greeter/GetHello'"
                )
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(6, "", true)]
    [InlineData(5, "", false)]
    [InlineData(6, ", MaxRetryAttempts = 5", false)]
    [InlineData(6, ", MaxRetryAttempts = null", false)]
    public async Task DefaultChannelLimitIsReported(int attempts, string settings, bool reports)
    {
        // Arrange
        var limit = reports ? $"{{|#0:{attempts}|}}" : attempts.ToString();
        var policy = $"new HedgingPolicy {{ MaxAttempts = {limit} }}";
        var test = new GrpcAnalyzerTest
        {
            TestCode = RetryTestSource.Wrap(
                RetryTestSource.Method(policy, Selector("safety.testing.Greeter", "GetHello")),
                settings
            ),
        };
        test.TestState.AdditionalFiles.Add(("service.proto", Proto));
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.CappedRetryAttempts)
                    .WithLocation(0)
                    .WithArguments(attempts, 5)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("safety.testing.Greeter", 3, 3)]
    [InlineData("safety.testing.Greeter", 9, 5)]
    [InlineData("GrpcSafety.Analyzers.Tests.Fixtures.Greeter", 3, 1)]
    public async Task RuntimeIgnoresMistypedSelectorsAndCapsAttempts(
        string service,
        int attempts,
        int expected
    )
    {
        // Arrange
        using var transport = new CaptureTransport();
        using var channel = GrpcChannel.ForAddress(
            "https://localhost",
            new GrpcChannelOptions
            {
                HttpHandler = transport,
                ServiceConfig = new ServiceConfig
                {
                    MethodConfigs =
                    {
                        new MethodConfig
                        {
                            Names =
                            {
                                new MethodName { Service = service, Method = "SayHello" },
                            },
                            HedgingPolicy = new HedgingPolicy
                            {
                                MaxAttempts = attempts,
                                NonFatalStatusCodes = { StatusCode.Unavailable },
                            },
                        },
                    },
                },
            }
        );
        var client = new Greeter.GreeterClient(channel);

        // Act
        using var call = client.SayHelloAsync(
            new HelloRequest(),
            deadline: DateTime.UtcNow.AddSeconds(30)
        );
        await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);

        // Assert
        Assert.Equal(expected, transport.Timeouts.Count);
    }

    private static string Selector(string service, string? method) =>
        method is null
            ? $"new MethodName {{ Service = \"{service}\" }}"
            : $"new MethodName {{ Service = \"{service}\", Method = \"{method}\" }}";

    private static GrpcAnalyzerTest CreateTest(string selector, string proto)
    {
        var test = new GrpcAnalyzerTest
        {
            TestCode = RetryTestSource.Wrap(RetryTestSource.Method(name: selector)),
        };
        test.TestState.AdditionalFiles.Add(("service.proto", proto));
        test.DisabledDiagnostics.Add(DiagnosticIds.UndeclaredIdempotency);
        return test;
    }
}
