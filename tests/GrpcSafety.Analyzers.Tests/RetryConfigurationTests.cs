using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class RetryConfigurationTests
{
    [Fact]
    public async Task StableLocalMethodConfigIsResolved()
    {
        // Arrange
        var setup = "MethodConfig method = {|#0:" + RetryTestSource.Method() + "|};";
        var test = CreateTest(RetryTestSource.Wrap("method", setup: setup));
        test.ExpectedDiagnostics.Add(RetryTestSource.Warning().WithLocation(0));

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("HedgingDelay = TimeSpan.Zero,", "")]
    [InlineData(
        "HedgingDelay = TimeSpan.FromSeconds(1),",
        "NonFatalStatusCodes = { StatusCode.Unavailable }"
    )]
    public async Task SupportedHedgingPolicyIsResolved(string delay, string codes)
    {
        // Arrange
        var method = RetryTestSource.Method(
            "new HedgingPolicy { MaxAttempts = 2, " + delay + codes + " }"
        );
        var test = CreateTest(RetryTestSource.Wrap("{|#0:" + method + "|}"));
        test.ExpectedDiagnostics.Add(
            RetryTestSource.Warning(attempts: 2, hedging: true).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("method.RetryPolicy.MaxAttempts = 1;")]
    [InlineData("Change(method);")]
    [InlineData("MethodConfig alias = method;")]
    [InlineData("method = new MethodConfig();")]
    [InlineData("method.Names.Clear();")]
    [InlineData("Action change = () => method.Names.Clear();")]
    public async Task MutableOrEscapedMethodConfigurationIsUnknown(string mutation)
    {
        // Arrange
        var setup = "MethodConfig method = " + RetryTestSource.Method() + "; " + mutation;
        var test = CreateTest(RetryTestSource.Wrap("method", setup: setup));
        test.Configure("grpc_safety.strict = true");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("new TimeSpan(0, 0, 1)", true)]
    [InlineData("new TimeSpan(0, 0, 0, 0, 500)", true)]
    [InlineData("TimeSpan.FromMilliseconds(500)", true)]
    [InlineData("TimeSpan.FromMilliseconds(500, 0)", true)]
    [InlineData("TimeSpan.FromSeconds(1, milliseconds: 500)", true)]
    [InlineData("new TimeSpan(0, 0, 0)", false)]
    [InlineData("TimeSpan.FromSeconds(1, milliseconds: -1500)", false)]
    [InlineData("TimeSpan.FromSeconds(Attempts())", false)]
    public async Task BackoffAcceptsEveryLiteralDuration(string backoff, bool valid)
    {
        // Arrange
        var policy = RetryTestSource.Retry.Replace(
            "InitialBackoff = TimeSpan.FromSeconds(1)",
            "InitialBackoff = " + backoff
        );
        var method = RetryTestSource.Method(policy);
        var test = CreateTest(RetryTestSource.Wrap(valid ? "{|#0:" + method + "|}" : method));
        if (valid)
            test.ExpectedDiagnostics.Add(RetryTestSource.Warning().WithLocation(0));
        test.DisabledDiagnostics.Add(DiagnosticIds.InvalidRetryPolicy);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("RetryThrottling = new RetryThrottlingPolicy { MaxTokens = 10, TokenRatio = 0.1 }")]
    [InlineData("LoadBalancingConfigs = { new RoundRobinConfig() }")]
    public async Task UnrelatedServiceConfigKeepsRetryPolicyVisible(string setting)
    {
        // Arrange
        var source = RetryTestSource
            .Wrap("{|#0:" + RetryTestSource.Method() + "|}")
            .Replace("{ MethodConfigs =", "{ " + setting + ", MethodConfigs =");
        var test = CreateTest(source);
        test.ExpectedDiagnostics.Add(RetryTestSource.Warning().WithLocation(0));

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task StableLocalPolicyIsResolved()
    {
        // Arrange
        var setup = "RetryPolicy policy = " + RetryTestSource.Retry + ";";
        var test = CreateTest(
            RetryTestSource.Wrap("{|#0:" + RetryTestSource.Method("policy") + "|}", setup: setup)
        );
        test.ExpectedDiagnostics.Add(RetryTestSource.Warning().WithLocation(0));

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task SharedPolicyWithAnotherMutableOwnerIsUnknown()
    {
        // Arrange
        var setup =
            "RetryPolicy policy = "
            + RetryTestSource.Retry
            + "; "
            + "MethodConfig other = new MethodConfig { RetryPolicy = policy }; other.RetryPolicy.MaxAttempts = 1;";
        var test = CreateTest(RetryTestSource.Wrap(RetryTestSource.Method("policy"), setup: setup));

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("options.MaxRetryAttempts = 1;", false)]
    [InlineData("options.MaxRetryAttempts = 2;", true)]
    [InlineData("options.ServiceConfig = null;", false)]
    [InlineData("Change(options);", false)]
    public async Task LaterFactoryCallbacksDetermineFinalConfiguration(
        string callback,
        bool expected
    )
    {
        // Arrange
        var method = RetryTestSource.Method();
        if (expected)
            method = "{|#0:" + method + "|}";
        var source = RetryTestSource.Wrap(method, "options.MaxRetryAttempts = 1;", factory: true);
        source = source.Replace(
            "options.MaxRetryAttempts = 1; });",
            "options.MaxRetryAttempts = 1; }).ConfigureChannel(options => { " + callback + " });"
        );
        var test = CreateTest(source, true);
        if (expected)
            test.ExpectedDiagnostics.Add(RetryTestSource.Warning(attempts: 2).WithLocation(0));

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task AmbiguousFactoryRegistrationDoesNotWarn()
    {
        // Arrange
        var source = RetryTestSource.Wrap(RetryTestSource.Method(), factory: true);
        source = source.Replace(
            "services.AddGrpcClient<Greeter.GreeterClient>().ConfigureChannel",
            "services.AddGrpcClient<Greeter.GreeterClient>(); services.AddGrpcClient<Greeter.GreeterClient>().ConfigureChannel"
        );
        var test = CreateTest(source, true);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task BothRetryAndHedgingOnSameMethodAreUnknown()
    {
        // Arrange
        var method = RetryTestSource
            .Method()
            .Replace(
                "RetryPolicy =",
                "HedgingPolicy = " + RetryTestSource.Hedging + ", RetryPolicy ="
            );
        var test = CreateTest(RetryTestSource.Wrap(method));
        test.DisabledDiagnostics.Add(DiagnosticIds.InvalidRetryPolicy);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("error")]
    [InlineData("none")]
    public async Task SeverityCanBeConfigured(string severity)
    {
        // Arrange
        var method = RetryTestSource.Method();
        if (severity == "error")
            method = "{|#0:" + method + "|}";
        var test = CreateTest(RetryTestSource.Wrap(method));
        test.Configure("dotnet_diagnostic.GRPC003.severity = " + severity);
        if (severity == "error")
        {
            test.SolutionTransforms.Add(
                (solution, projectId) =>
                {
                    var options = solution.GetProject(projectId)!.CompilationOptions!;
                    return solution.WithProjectCompilationOptions(
                        projectId,
                        options.WithSpecificDiagnosticOptions(
                            options.SpecificDiagnosticOptions.SetItem(
                                DiagnosticIds.UndeclaredIdempotency,
                                ReportDiagnostic.Error
                            )
                        )
                    );
                }
            );
            test.ExpectedDiagnostics.Add(
                RetryTestSource.Warning().WithSeverity(DiagnosticSeverity.Error).WithLocation(0)
            );
        }

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static GrpcAnalyzerTest CreateTest(string source, bool factory = false)
    {
        var test = new GrpcAnalyzerTest { TestCode = source };
        test.TestState.AdditionalFiles.Add(("service.proto", RetryTestSource.Proto));
        if (factory)
            test.AddClientFactoryReferences();
        return test;
    }
}
