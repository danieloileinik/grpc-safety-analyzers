using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class EditorConfigTests
{
    [Fact]
    public async Task RuleSeverityCanBeDisabled()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $"{GrpcTestSource.DirectClient}.SayHello(new HelloRequest());"
            ),
        };
        test.Configure("dotnet_diagnostic.GRPC001.severity = none");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task CompilationOptionsCanRaiseSeverityToError()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $"{{|#0:{GrpcTestSource.DirectClient}.SayHello(new HelloRequest())|}};"
            ),
        };
        test.SolutionTransforms.Add(
            (solution, projectId) =>
            {
                var options = solution.GetProject(projectId)!.CompilationOptions!;
                return solution.WithProjectCompilationOptions(
                    projectId,
                    options.WithSpecificDiagnosticOptions(
                        options.SpecificDiagnosticOptions.SetItem(
                            DiagnosticIds.MissingDeadline,
                            ReportDiagnostic.Error
                        )
                    )
                );
            }
        );
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.MissingDeadline)
                .WithLocation(0)
                .WithSeverity(DiagnosticSeverity.Error)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("ListHello(new HelloRequest())", "false", null)]
    [InlineData("UploadHello()", "false", null)]
    [InlineData("StreamHello()", "false", null)]
    [InlineData("SayHello(new HelloRequest())", "false", DiagnosticIds.MissingDeadline)]
    [InlineData("ListHello(new HelloRequest())", "true", DiagnosticIds.MissingDeadline)]
    [InlineData("ListHello(new HelloRequest())", "invalid", DiagnosticIds.MissingDeadline)]
    public async Task StreamingDeadlineIsOptionalOnRequest(string call, string value, string? id)
    {
        // Arrange
        var invocation = $"{GrpcTestSource.DirectClient}.{call}";
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                (id is null ? invocation : "{|#0:" + invocation + "|}") + ";"
            ),
        };
        test.Configure($"grpc_safety.require_streaming_deadline = {value}");
        if (id is not null)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(id, DiagnosticSeverity.Warning).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task OptionalStreamingDeadlineStillRequiresParentCancellation()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcHandlerSource.Wrap(
                $"{{|#0:{GrpcTestSource.DirectClient}.ListHello(request)|}};"
            ),
        };
        test.Configure("grpc_safety.require_streaming_deadline = false");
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
    [InlineData("Search, Say", "", false)]
    [InlineData("Say", "", false)]
    [InlineData("Sa", "", true)]
    [InlineData("say", "", true)]
    [InlineData(", ,", "", true)]
    [InlineData("Say", "grpc_safety.require_explicit_idempotency = true", true)]
    public async Task SafeMethodPrefixesExtendTheReadConvention(
        string prefixes,
        string extra,
        bool reports
    )
    {
        // Arrange
        var method = RetryTestSource.Method();
        var test = new GrpcAnalyzerTest
        {
            TestCode = RetryTestSource.Wrap(reports ? "{|#0:" + method + "|}" : method),
        };
        test.TestState.AdditionalFiles.Add(("service.proto", RetryTestSource.Proto));
        test.Configure($"grpc_safety.safe_method_prefixes = {prefixes}\n{extra}");
        if (reports)
            test.ExpectedDiagnostics.Add(
                (
                    extra.Length > 0
                        ? RetryTestSource.Warning(
                            reason: "an explicit idempotency declaration is required"
                        )
                        : RetryTestSource.Warning()
                ).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }
}
