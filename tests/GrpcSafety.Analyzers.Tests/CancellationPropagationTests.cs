using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class CancellationPropagationTests
{
    [Theory]
    [InlineData("", "deadline: context.Deadline")]
    [InlineData("", "deadline: context.Deadline, cancellationToken: CancellationToken.None")]
    [InlineData("", "deadline: context.Deadline, cancellationToken: default")]
    [InlineData(
        "CancellationToken token = new CancellationToken(false);",
        "deadline: context.Deadline, cancellationToken: token"
    )]
    [InlineData(
        "",
        "options: new CallOptions(deadline: context.Deadline).WithHeaders(new Metadata())"
    )]
    [InlineData(
        "CallOptions options = new CallOptions(cancellationToken: context.CancellationToken);",
        "options: options.WithCancellationToken(default).WithDeadline(context.Deadline)"
    )]
    public async Task KnownMissingTokenReportsEvenWithDeadline(string setup, string arguments)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcHandlerSource.Wrap(
                $$"""
                {{setup}}
                {|#0:{{GrpcTestSource.DirectClient}}.SayHello(request, {{arguments}})|};
                """
            ),
        };
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.MissingCancellationPropagation).WithLocation(
                0
            )
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("", "deadline: context.Deadline, cancellationToken: context.CancellationToken")]
    [InlineData(
        "using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, new CancellationToken());",
        "deadline: context.Deadline, cancellationToken: linked.Token"
    )]
    [InlineData(
        "CallOptions options = new CallOptions(deadline: context.Deadline, cancellationToken: context.CancellationToken);",
        "options: options.WithHeaders(new Metadata())"
    )]
    [InlineData(
        "ContextPropagationToken propagation = context.CreatePropagationToken();",
        "options: new CallOptions(deadline: context.Deadline, propagationToken: propagation)"
    )]
    [InlineData(
        "CancellationToken token = default; token = context.CancellationToken;",
        "deadline: context.Deadline, cancellationToken: token"
    )]
    public async Task PropagatedOrUnresolvedTokenDoesNotReport(string setup, string arguments)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcHandlerSource.Wrap(
                $$"""
                {{setup}}
                {{GrpcTestSource.DirectClient}}.SayHello(request, {{arguments}});
                """
            ),
        };

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task UnresolvedInjectionDoesNotProveMissingCancellationInStrictMode()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcHandlerSource.Wrap(
                "client.SayHello(request, deadline: context.Deadline);",
                constructor: "(Greeter.GreeterClient client)"
            ),
        };
        test.Configure("grpc_safety.strict = true");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }
}
