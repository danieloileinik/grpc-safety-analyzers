using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class ExplicitIdempotencyTests
{
    private const string Required = "an explicit idempotency declaration is required";
    private const string GetOrder =
        "new MethodName { Service = \"store.Orders\", Method = \"GetOrder\" }";

    [Theory]
    [InlineData("true", false, true)]
    [InlineData("TRUE", true, true)]
    [InlineData("false", true, false)]
    [InlineData("invalid", false, false)]
    public async Task ExplicitRequirementIsIndependentOfStrictDeadlines(
        string setting,
        bool factory,
        bool warning
    )
    {
        // Arrange
        var policy = RetryTestSource.Method(name: GetOrder);
        var test = new GrpcAnalyzerTest
        {
            TestCode = RetryTestSource.Wrap(
                warning ? "{|#0:" + policy + "|}" : policy,
                factory: factory
            ),
        };
        if (factory)
            test.AddClientFactoryReferences();
        test.Configure(
            $"grpc_safety.require_explicit_idempotency = {setting}\ngrpc_safety.strict = true"
        );
        if (warning)
            test.ExpectedDiagnostics.Add(
                RetryTestSource.Warning("store.Orders/GetOrder", Required).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("IDEMPOTENT", null)]
    [InlineData("NO_SIDE_EFFECTS", null)]
    [InlineData("IDEMPOTENCY_UNKNOWN", "the contract declares IDEMPOTENCY_UNKNOWN")]
    [InlineData("FUTURE_VALUE", "the idempotency declaration is ambiguous or unsupported")]
    public async Task ExplicitRequirementHonorsContract(string declaration, string? reason)
    {
        // Arrange
        var policy = RetryTestSource.Method(RetryTestSource.Hedging, GetOrder);
        var test = new GrpcAnalyzerTest
        {
            TestCode = RetryTestSource.Wrap(reason is null ? policy : "{|#0:" + policy + "|}"),
        };
        test.Configure("grpc_safety.require_explicit_idempotency = true");
        test.TestState.AdditionalFiles.Add(
            (
                "store.proto",
                $$"""
                package store;
                service Orders {
                    rpc GetOrder (R) returns (R) { option idempotency_level = {{declaration}}; }
                }
                """
            )
        );
        if (reason is not null)
            test.ExpectedDiagnostics.Add(
                RetryTestSource
                    .Warning("store.Orders/GetOrder", reason, hedging: true)
                    .WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task ServicePolicyReportsFirstUncoveredRpcInOrdinalOrderWithChannelCap()
    {
        // Arrange
        var broad = RetryTestSource.Method(
            RetryTestSource.Retry.Replace("MaxAttempts = 3", "MaxAttempts = {|#1:9|}"),
            "new MethodName { Service = \"store.Orders\" }"
        );
        var specific = "new MethodConfig { Names = { " + GetOrder + " } }";
        var test = new GrpcAnalyzerTest
        {
            TestCode = RetryTestSource.Wrap("{|#0:" + broad + "|}, " + specific),
        };
        test.Configure("grpc_safety.require_explicit_idempotency = true");
        test.TestState.AdditionalFiles.Add(
            (
                "store.proto",
                """
                package store;
                service Orders {
                    rpc ListOrders (R) returns (R);
                    rpc GetOrder (R) returns (R);
                    rpc GetShipping (R) returns (R);
                }
                """
            )
        );
        test.ExpectedDiagnostics.Add(
            RetryTestSource
                .Warning("store.Orders/GetShipping", Required, attempts: 5)
                .WithLocation(0)
        );
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.CappedRetryAttempts)
                .WithLocation(1)
                .WithArguments(9, 5)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task DefaultPolicyUsesCallSiteSettingAndLinksBackToPolicy()
    {
        // Arrange
        var client = RetryCallSource.Client("{|#1:" + RetryCallSource.DefaultMethod() + "|}");
        var test = new GrpcAnalyzerTest
        {
            TestCode = RetryCallSource.Wrap(
                $$"""
                var client = {{client}};
                using var stream = {|#0:client.ListHello(new HelloRequest(), deadline: DateTime.UtcNow.AddSeconds(5))|};
                """
            ),
        };
        test.AddGeneratedClientSource();
        test.Configure("grpc_safety.require_explicit_idempotency = true");
        test.ExpectedDiagnostics.Add(
            RetryTestSource
                .Warning("safety.testing.Greeter/ListHello", Required)
                .WithLocation(0)
                .WithLocation(1)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }
}
