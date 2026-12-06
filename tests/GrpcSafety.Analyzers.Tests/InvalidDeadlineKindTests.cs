using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class InvalidDeadlineKindTests
{
    [Theory]
    [InlineData("DateTime.Now")]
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
                {{GrpcTestSource.DirectClient}}.SayHello(new HelloRequest(), deadline: new DateTime(0L, DateTimeKind.Local));
                """
            ),
        };
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.MissingDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task OpaqueOffsetOnLocalClockCanProduceASpecialValue()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $$"""
                var now = DateTime.Now;
                {{GrpcTestSource.DirectClient}}.SayHello(new HelloRequest(), deadline: now.AddTicks(DateTime.MinValue.Ticks - now.Ticks));
                """
            ),
        };

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }
}
