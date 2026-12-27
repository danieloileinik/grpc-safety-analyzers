using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class InvalidDeadlineKindTests
{
    [Theory]
    [InlineData("DateTime.Now")]
    [InlineData("DateTime.UtcNow.ToLocalTime()")]
    [InlineData("DateTimeOffset.UtcNow.AddSeconds(5).DateTime")]
    [InlineData("DateTimeOffset.Now.LocalDateTime")]
    [InlineData("DateTime.Now + TimeSpan.FromSeconds(5)")]
    [InlineData("DateTime.Now.Add(TimeSpan.FromSeconds(5))")]
    [InlineData("DateTime.Now.Subtract(TimeSpan.FromSeconds(1))")]
    [InlineData("DateTime.Now - TimeSpan.FromMinutes(1)")]
    [InlineData("DateTime.Now.AddSeconds(3f)")]
    [InlineData("DateTimeOffset.Now.DateTime")]
    [InlineData("DateTimeOffset.UtcNow.DateTime")]
    [InlineData("new DateTime?(DateTime.Now)")]
    [InlineData("DateTime.Now.AddSeconds(5)")]
    [InlineData("DateTime.Today.AddDays(1)")]
    [InlineData("new DateTime(2030, 1, 1)")]
    [InlineData("new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Local)")]
    [InlineData("new DateTime(2030, 1, 1, 0, 0, 0, 0, 1, DateTimeKind.Unspecified)")]
    [InlineData("new DateTime(10L, DateTimeKind.Local)")]
    public async Task ReportsInvalidDeadlineAtTheArgument(string deadline)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $$"""{{GrpcTestSource.DirectClient}}.SayHello(new HelloRequest(), deadline: {|#0:{{deadline}}|});"""
            ),
        };
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.InvalidDeadlineKind).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task InvalidDeadlineReplacedInCallOptionsDoesNotReport()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $$"""
                CallOptions options = new CallOptions(deadline: DateTime.Now);
                {{GrpcTestSource.DirectClient}}.SayHello(new HelloRequest(), options.WithDeadline(DateTime.UtcNow.AddSeconds(5)));
                """
            ),
        };

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task InvalidDeadlineInAliasedOptionsReportsAtTheirUse()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $$"""
                CallOptions options = new CallOptions(deadline: DateTime.Now);
                {{GrpcTestSource.DirectClient}}.SayHello(new HelloRequest(), {|#0:options|});
                """
            ),
        };
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.InvalidDeadlineKind).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task InvalidDeadlineTakesPriorityOverMissingCancellation()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcHandlerSource.Wrap(
                $$"""{{GrpcTestSource.DirectClient}}.SayHello(request, options: new CallOptions().WithDeadline({|#0:DateTime.Now|}));"""
            ),
        };
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.InvalidDeadlineKind).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task LocalKindOnMaximumTicksStillMeansNoDeadline()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $$"""
                {|#0:{{GrpcTestSource.DirectClient}}.SayHello(new HelloRequest(), deadline: new DateTime(3155378975999999999L, DateTimeKind.Local))|};
                {{GrpcTestSource.DirectClient}}.SayHello(new HelloRequest(), deadline: {|#1:new DateTime(0L, DateTimeKind.Local)|});
                """
            ),
        };
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.MissingDeadline).WithLocation(0)
        );
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.ExpiredDeadline).WithLocation(1)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("DateTime.Now.Add(timeout)")]
    [InlineData("DateTime.Now + timeout")]
    [InlineData("DateTime.Now - timeout")]
    [InlineData("DateTime.Now.AddSeconds(seconds)")]
    [InlineData("DateTime.Today.AddDays(1).Add(timeout)")]
    [InlineData("DateTimeOffset.UtcNow.Add(timeout).DateTime")]
    public async Task RuntimeOffsetDoesNotHideTheLocalClock(string deadline)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $$"""client.SayHello(new HelloRequest(), deadline: {|#0:{{deadline}}|});""",
                "Greeter.GreeterClient client, TimeSpan timeout, int seconds"
            ),
        };
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.InvalidDeadlineKind).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("at.DateTime", true)]
    [InlineData("at.LocalDateTime", true)]
    [InlineData("at.AddSeconds(5).DateTime", true)]
    [InlineData("date.ToLocalTime()", true)]
    [InlineData("time.GetUtcNow().DateTime.AddSeconds(5)", true)]
    [InlineData("time.GetLocalNow().DateTime", true)]
    [InlineData("at.UtcDateTime", false)]
    [InlineData("time.GetUtcNow().UtcDateTime.AddSeconds(5)", false)]
    [InlineData("DateTimeOffset.MaxValue.DateTime", false)]
    [InlineData("date", false)]
    public async Task ConversionFixesTheKindOfAnyValue(string deadline, bool reports)
    {
        // Arrange
        var argument = reports ? $$"""{|#0:{{deadline}}|}""" : deadline;
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $"client.SayHello(new HelloRequest(), deadline: {argument});",
                "Greeter.GreeterClient client, DateTimeOffset at, DateTime date, TimeProvider time"
            ),
        };
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.InvalidDeadlineKind).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("DateTime.UtcNow.Add(timeout)")]
    [InlineData("DateTime.UtcNow - timeout")]
    [InlineData("DateTime.MinValue.Add(timeout)")]
    [InlineData("DateTime.Now.Add(timeout).ToUniversalTime()")]
    [InlineData("DateTimeOffset.Now.Add(timeout).UtcDateTime")]
    public async Task RuntimeOffsetOnAnAcceptedValueDoesNotReport(string deadline)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $"client.SayHello(new HelloRequest(), deadline: {deadline});",
                "Greeter.GreeterClient client, TimeSpan timeout"
            ),
        };

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }
}
