using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class IgnoredCallOptionsTests
{
    [Theory]
    [InlineData("options.WithDeadline(DateTime.UtcNow.AddSeconds(5))", "WithDeadline")]
    [InlineData("options.WithCancellationToken(default)", "WithCancellationToken")]
    [InlineData("options.WithHeaders(new Metadata())", "WithHeaders")]
    [InlineData("options.WithWriteOptions(null)", "WithWriteOptions")]
    [InlineData("options.WithCredentials(null)", "WithCredentials")]
    [InlineData("options.WithPropagationToken(null)", "WithPropagationToken")]
    [InlineData("options.WithWaitForReady()", "WithWaitForReady")]
    [InlineData("options.WithHeaders(null).WithWaitForReady()", "WithWaitForReady")]
    [InlineData("maybe?.WithWaitForReady()", "WithWaitForReady")]
    public async Task DiscardedCopyReportsOnceAtTheWholeExpression(string expression, string method)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $"{{|#0:{expression}|}};",
                "CallOptions options, CallOptions? maybe"
            ),
        };
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.IgnoredCallOptions)
                .WithLocation(0)
                .WithArguments(method)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("Action discard = () => {|#0:options.WithWaitForReady()|};")]
    [InlineData("void Discard() => {|#0:options.WithWaitForReady()|};")]
    public async Task VoidExpressionBodiesDiscardTheCopy(string declaration)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(declaration, "CallOptions options"),
        };
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.IgnoredCallOptions)
                .WithLocation(0)
                .WithArguments("WithWaitForReady")
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("options = options.WithWaitForReady();")]
    [InlineData("var updated = options.WithDeadline(DateTime.UtcNow);")]
    [InlineData("client.SayHello(new HelloRequest(), options.WithCancellationToken(default));")]
    [InlineData("Func<CallOptions> build = () => options.WithWaitForReady();")]
    [InlineData("_ = options.WithWaitForReady();")]
    [InlineData("int WithDeadline() => 42; WithDeadline();")]
    [InlineData("new Other().WithWaitForReady();")]
    public async Task UsedResultsAndUnrelatedMethodsAreIgnored(string body)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode =
                GrpcTestSource.Wrap(body, "CallOptions options, Greeter.GreeterClient client")
                + "\nclass Other { public Other WithWaitForReady() => this; }",
        };

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }
}
