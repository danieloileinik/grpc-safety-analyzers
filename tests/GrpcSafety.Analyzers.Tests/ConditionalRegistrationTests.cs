using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class ConditionalRegistrationTests
{
    [Theory]
    [InlineData(true, "if (!enabled) return;", false)]
    [InlineData(false, "if (!enabled) return;", false)]
    [InlineData(true, "if (enabled)", false)]
    [InlineData(false, "if (enabled)", false)]
    [InlineData(true, "", true)]
    [InlineData(false, "", true)]
    [InlineData(false, "Action other = () => { return; };", true)]
    public async Task OnlyUnconditionalConfigurationConfirmsRetries(
        bool topLevel,
        string guard,
        bool reports
    )
    {
        // Arrange
        var registration = $$"""
            var builder = services.AddGrpcClient<Greeter.GreeterClient>();
            {{guard}}
            builder.ConfigureChannel(o => o.ServiceConfig = new ServiceConfig {
                MethodConfigs = { {{RetryCallSource.DefaultMethod(RetryTestSource.Hedging)}} }
            });
            """;
        var setup = topLevel
            ? "IServiceCollection services = null; bool enabled = DateTime.UtcNow.Day < 10;\n"
                + registration
            : $$"""
                static class Setup
                {
                    public static void Add(IServiceCollection services, bool enabled)
                    {
                        {{registration}}
                    }
                }
                """;
        const string call = "client.SayHello(new HelloRequest())";
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using System;
                using Grpc.Net.Client.Configuration;
                using GrpcSafety.Analyzers.Tests.Fixtures;
                using Microsoft.Extensions.DependencyInjection;

                {{setup}}

                sealed class Caller(Greeter.GreeterClient client)
                {
                    public void Send() => {{(reports ? "{|#0:" + call + "|}" : call)}};
                }
                """,
        };
        test.AddClientFactoryReferences();
        if (topLevel)
            test.SolutionTransforms.Add(
                (solution, projectId) =>
                {
                    var options = solution.GetProject(projectId)!.CompilationOptions!;
                    return solution.WithProjectCompilationOptions(
                        projectId,
                        options.WithOutputKind(OutputKind.ConsoleApplication)
                    );
                }
            );
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.RetryWithoutDeadline).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }
}
