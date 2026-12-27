using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class ExpiredDeadlineTests
{
    [Theory]
    [InlineData("DateTime.MinValue")]
    [InlineData("default(DateTime)")]
    [InlineData("new DateTime()")]
    [InlineData("new DateTime(0L, DateTimeKind.Utc)")]
    [InlineData("new DateTime?(DateTime.MinValue)")]
    [InlineData("DateTime.UtcNow")]
    [InlineData("DateTime.UtcNow.Date")]
    [InlineData("DateTime.UtcNow.AddSeconds(-1)")]
    [InlineData("DateTime.UtcNow.AddMinutes(0)")]
    [InlineData("DateTime.UtcNow + TimeSpan.Zero")]
    [InlineData("DateTime.UtcNow + new TimeSpan()")]
    [InlineData("DateTime.UtcNow.Subtract(TimeSpan.FromSeconds(1))")]
    [InlineData("DateTime.UtcNow.Add(TimeSpan.FromMinutes(-1))")]
    [InlineData("DateTime.UtcNow - TimeSpan.FromTicks(10)")]
    [InlineData("DateTime.UtcNow + TimeSpan.FromSeconds(-3)")]
    [InlineData("DateTime.UtcNow.AddSeconds(-1).AddTicks(-1)")]
    [InlineData("DateTimeOffset.UtcNow.UtcDateTime")]
    [InlineData("DateTimeOffset.Now.UtcDateTime")]
    [InlineData("DateTimeOffset.Now.AddSeconds(-1).UtcDateTime")]
    public async Task ExplicitlyExpiredDeadlineIsReportedEvenForUnresolvedClients(string expression)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $$"""client.SayHello(new HelloRequest(), deadline: {|#0:{{expression}}|});""",
                "Greeter.GreeterClient client"
            ),
        };
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.ExpiredDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("DateTime.UtcNow.AddSeconds(5)")]
    [InlineData("DateTime.UtcNow + TimeSpan.FromSeconds(1)")]
    [InlineData("DateTime.UtcNow - TimeSpan.FromSeconds(-2)")]
    [InlineData("DateTime.UtcNow.AddSeconds(3).AddSeconds(-1)")]
    [InlineData("DateTime.UtcNow.AddSeconds(offset)")]
    [InlineData("DateTimeOffset.Now.AddMinutes(1).UtcDateTime")]
    [InlineData("DateTime.UtcNow.AddMinutes(double.NaN)")]
    [InlineData("context.Deadline.AddSeconds(-1)")]
    [InlineData("context.Deadline - TimeSpan.FromSeconds(1)")]
    public async Task FutureOrUnknownValuesDoNotReport(string expression)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcHandlerSource.Wrap(
                $$"""
                var offset = request.Name.Length;
                {{GrpcTestSource.DirectClient}}.SayHello(request, deadline: {{expression}}, cancellationToken: context.CancellationToken);
                """
            ),
        };

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("DateTime.UtcNow.AddSeconds(unchecked((uint)negative))")]
    [InlineData("DateTime.UtcNow.AddSeconds(converted)")]
    [InlineData("DateTime.UtcNow + Offsets.Zero")]
    public async Task NumericCastsAndCustomFieldsDoNotProveExpiration(string expression)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode =
                GrpcTestSource.Wrap(
                    $$"""
                    var negative = -1;
                    var converted = unchecked((uint)negative);
                    client.SayHello(new HelloRequest(), deadline: {{expression}});
                    """,
                    "Greeter.GreeterClient client"
                )
                + "\nstatic class Offsets { public static readonly TimeSpan Zero = TimeSpan.FromSeconds(10); }",
        };

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task OnlyEffectiveDeadlineIsCheckedBeforeMissingCancellation()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcHandlerSource.Wrap(
                $$"""
                var client = {{GrpcTestSource.DirectClient}};
                var timeout = TimeSpan.FromSeconds(3);
                var now = DateTime.UtcNow;
                var expired = new CallOptions().WithDeadline(now - timeout);
                client.SayHello(request, {|#0:expired|});
                client.SayHello(request, expired.WithDeadline(context.Deadline).WithCancellationToken(context.CancellationToken));
                client.SayHello(request, new CallOptions().WithDeadline({|#1:DateTime.MinValue|}));
                """
            ),
        };
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.ExpiredDeadline).WithLocation(0)
        );
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.ExpiredDeadline).WithLocation(1)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }
}
