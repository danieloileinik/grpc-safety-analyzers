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

public sealed class InvalidRetryPolicyTests
{
    private const string Attempts = "MaxAttempts = 3, ";
    private const string Backoff =
        "InitialBackoff = TimeSpan.FromSeconds(1), MaxBackoff = TimeSpan.FromSeconds(5), ";
    private const string Codes = "RetryableStatusCodes = { StatusCode.Unavailable }";

    [Theory]
    [InlineData("{|#0:new RetryPolicy { }|}", "'MaxAttempts' must be greater than 1")]
    [InlineData(
        "new RetryPolicy { MaxAttempts = {|#0:1|}, "
            + Backoff
            + "BackoffMultiplier = 2, "
            + Codes
            + " }",
        "'MaxAttempts' must be greater than 1"
    )]
    [InlineData(
        "{|#0:new RetryPolicy { MaxAttempts = 3 }|}",
        "'InitialBackoff' must be greater than zero"
    )]
    [InlineData(
        "new RetryPolicy { MaxAttempts = Attempts(), InitialBackoff = {|#0:TimeSpan.Zero|} }",
        "'InitialBackoff' must be greater than zero"
    )]
    [InlineData(
        "{|#0:new RetryPolicy { " + Attempts + "InitialBackoff = TimeSpan.FromSeconds(1) }|}",
        "'MaxBackoff' must be greater than zero"
    )]
    [InlineData(
        "new RetryPolicy { " + Attempts + Backoff + "BackoffMultiplier = {|#0:0|}, " + Codes + " }",
        "'BackoffMultiplier' must be greater than zero"
    )]
    [InlineData(
        "{|#0:new RetryPolicy { " + Attempts + Backoff + "BackoffMultiplier = 2 }|}",
        "'RetryableStatusCodes' must not be empty"
    )]
    [InlineData("{|#0:new HedgingPolicy()|}", "'MaxAttempts' must be greater than 1")]
    [InlineData(
        "new HedgingPolicy { MaxAttempts = 2, HedgingDelay = {|#0:TimeSpan.FromSeconds(-1)|} }",
        "'HedgingDelay' must not be negative"
    )]
    public async Task RejectedPolicyIsReported(string policy, string reason)
    {
        // Arrange
        var test = CreateTest(RetryTestSource.Method(policy));
        test.ExpectedDiagnostics.Add(Rejected(reason));

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(RetryTestSource.Retry)]
    [InlineData(RetryTestSource.Hedging)]
    [InlineData("new HedgingPolicy { MaxAttempts = 2, HedgingDelay = TimeSpan.Zero }")]
    [InlineData("new HedgingPolicy { MaxAttempts = Attempts() }")]
    [InlineData(
        "new RetryPolicy { MaxAttempts = 2, "
            + Backoff
            + "BackoffMultiplier = Attempts(), "
            + Codes
            + " }"
    )]
    [InlineData("CreatePolicy()")]
    public async Task AcceptedOrRuntimePolicyIsNotReported(string policy)
    {
        // Arrange
        var test = CreateTest(RetryTestSource.Method(policy));

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task CombinedPoliciesAreReported()
    {
        // Arrange
        var method = RetryTestSource
            .Method()
            .Replace(
                "RetryPolicy =",
                "HedgingPolicy = " + RetryTestSource.Hedging + ", RetryPolicy ="
            );
        var test = CreateTest("{|#0:" + method + "|}");
        test.ExpectedDiagnostics.Add(Rejected("it combines a retry policy with a hedging policy"));

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("new MethodName { Service = \"a.B\", Method = \"C\" }", "a.B/C")]
    [InlineData("new MethodName { Service = \"a.B\" }", "a.B")]
    [InlineData("MethodName.Default", "MethodName.Default")]
    public async Task RepeatedSelectorIsReported(string name, string selector)
    {
        // Arrange
        var test = CreateTest(
            $"new MethodConfig {{ Names = {{ {name} }} }}, new MethodConfig {{ Names = {{ {{|#0:{name}|}} }} }}"
        );
        test.ExpectedDiagnostics.Add(Rejected($"the selector '{selector}' is repeated"));

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadableOptionsDoNotHideTheMistake(bool factory)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode =
                RetryTestSource.Wrap(
                    RetryTestSource.Method("{|#0:new HedgingPolicy()|}"),
                    factory
                        ? "options.HttpHandler = new Custom();"
                        : ", HttpHandler = new Custom()",
                    factory: factory
                ) + "public sealed class Custom : System.Net.Http.DelegatingHandler;",
        };
        if (factory)
            test.AddClientFactoryReferences();
        test.ExpectedDiagnostics.Add(Rejected("'MaxAttempts' must be greater than 1"));

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("RetryPolicy = " + RetryTestSource.Retry, true)]
    [InlineData("HedgingPolicy = new HedgingPolicy()", true)]
    [InlineData("RetryPolicy = null", false)]
    [InlineData("", false)]
    public async Task PolicyWithoutNamesIsReported(string policy, bool reports)
    {
        // Arrange
        var method = $"new MethodConfig {{ {policy} }}";
        var test = CreateTest(reports ? "{|#0:" + method + "|}" : method);
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.NamelessMethodConfig).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    public static TheoryData<string, bool, Action<MethodConfig>> RuntimeCases =>
        new()
        {
            { "valid", true, _ => { } },
            { "MaxAttempts", false, method => method.RetryPolicy!.MaxAttempts = 1 },
            { "InitialBackoff", false, method => method.RetryPolicy!.InitialBackoff = null },
            { "MaxBackoff", false, method => method.RetryPolicy!.MaxBackoff = TimeSpan.Zero },
            { "BackoffMultiplier", false, method => method.RetryPolicy!.BackoffMultiplier = 0 },
            { "codes", false, method => method.RetryPolicy!.RetryableStatusCodes.Clear() },
            { "both", false, method => method.HedgingPolicy = new() { MaxAttempts = 2 } },
            {
                "hedging without a delay",
                true,
                method =>
                {
                    method.RetryPolicy = null;
                    method.HedgingPolicy = new() { MaxAttempts = 2 };
                }
            },
            {
                "negative delay",
                false,
                method =>
                {
                    method.RetryPolicy = null;
                    method.HedgingPolicy = new()
                    {
                        MaxAttempts = 2,
                        HedgingDelay = TimeSpan.FromSeconds(-1),
                    };
                }
            },
        };

    [Theory]
    [MemberData(nameof(RuntimeCases), DisableDiscoveryEnumeration = true)]
    public async Task RuntimeRejectsAnInvalidPolicyAtTheFirstCall(
        string label,
        bool valid,
        Action<MethodConfig> change
    )
    {
        // Arrange
        using var transport = new CaptureTransport();
        var method = CreateMethod(MethodName.Default);
        change(method);
        using var channel = CreateChannel(transport, method);
        var client = new Greeter.GreeterClient(channel);

        // Act
        var error = await Record.ExceptionAsync(() =>
            client.SayHelloAsync(new HelloRequest()).ResponseAsync
        );

        // Assert
        Assert.True(valid == error is RpcException, label);
        Assert.True(valid || error is InvalidOperationException, label);
    }

    [Fact]
    public async Task RuntimeIgnoresAPolicyWithoutNames()
    {
        // Arrange
        using var transport = new CaptureTransport();
        using var channel = CreateChannel(transport, CreateMethod());
        var client = new Greeter.GreeterClient(channel);

        // Act
        await Assert.ThrowsAsync<RpcException>(() =>
            client.SayHelloAsync(new HelloRequest()).ResponseAsync
        );

        // Assert
        Assert.Single(transport.Timeouts);
    }

    [Fact]
    public void RuntimeRejectsARepeatedSelectorAtChannelCreation()
    {
        // Arrange
        using var transport = new CaptureTransport();

        // Act
        var error = Record.Exception(() =>
            CreateChannel(
                transport,
                CreateMethod(MethodName.Default),
                CreateMethod(MethodName.Default)
            )
        );

        // Assert
        Assert.IsType<InvalidOperationException>(error);
    }

    private static DiagnosticResult Rejected(string reason) =>
        new DiagnosticResult(DiagnosticDescriptors.InvalidRetryPolicy)
            .WithLocation(0)
            .WithArguments(reason);

    private static GrpcAnalyzerTest CreateTest(string methods)
    {
        var test = new GrpcAnalyzerTest
        {
            TestCode = RetryTestSource
                .Wrap(methods)
                .Replace(
                    "private static int Attempts()",
                    "private static RetryPolicy CreatePolicy() => new();\n    private static int Attempts()"
                ),
        };
        test.DisabledDiagnostics.Add(DiagnosticIds.UndeclaredIdempotency);
        return test;
    }

    private static MethodConfig CreateMethod(params MethodName[] names)
    {
        var method = new MethodConfig
        {
            RetryPolicy = new RetryPolicy
            {
                MaxAttempts = 2,
                InitialBackoff = TimeSpan.FromMilliseconds(1),
                MaxBackoff = TimeSpan.FromMilliseconds(1),
                BackoffMultiplier = 1,
                RetryableStatusCodes = { StatusCode.Unavailable },
            },
        };
        foreach (var name in names)
            method.Names.Add(name);

        return method;
    }

    private static GrpcChannel CreateChannel(
        CaptureTransport transport,
        params MethodConfig[] methods
    )
    {
        var service = new ServiceConfig();
        foreach (var method in methods)
            service.MethodConfigs.Add(method);

        return GrpcChannel.ForAddress(
            "https://localhost",
            new GrpcChannelOptions { HttpHandler = transport, ServiceConfig = service }
        );
    }
}
