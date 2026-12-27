using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Xunit;
using static GrpcSafety.Analyzers.Tests.TestSupport.CodeFixRunner;

namespace GrpcSafety.Analyzers.Tests;

public sealed class RetryCodeFixTests
{
    private const string Idempotent =
        "new MethodName { Service = \"safety.testing.Greeter\", Method = \"SaveHello\" }";

    [Theory]
    [InlineData(
        "new MethodName { Service = \"Greeter\", Method = \"SaveHello\" }",
        "new MethodName { Service = \"safety.testing.Greeter\", Method = \"SaveHello\" }"
    )]
    [InlineData(
        "new() { Service = \"safety.testing.Greeter\", Method = \"saveHello\" }",
        "new() { Service = \"safety.testing.Greeter\", Method = \"SaveHello\" }"
    )]
    [InlineData(
        "new MethodName { Method = \"SaveHelloAsync\", Service = Service }",
        "new MethodName { Method = \"SaveHello\", Service = Service }"
    )]
    [InlineData("new MethodName { Service = \"safety.testing.Greeter\", Method = Rpc }", null)]
    [InlineData(
        "new MethodName { Service = \"safety.testing.Greeter\", Method = \"Unknown\" }",
        null
    )]
    public async Task SelectorFixUsesTheContractName(string name, string? expected)
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            Source(RetryTestSource.Method(name: name)),
            proto: RetryTestSource.Proto
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));

        // Act
        var updated = await ApplyFixAsync(document, diagnostic);

        // Assert
        Assert.Equal(DiagnosticIds.UnmatchedRetrySelector, diagnostic.Id);
        if (expected is null)
        {
            Assert.Null(updated);
            return;
        }

        Assert.NotNull(updated);
        Assert.Contains(expected, (await updated.GetTextAsync()).ToString());
        Assert.Empty(await AnalyzeAsync(updated));
    }

    [Theory]
    [InlineData("Set MaxAttempts to 5", "new HedgingPolicy { MaxAttempts = 5 }")]
    [InlineData(
        "Set MaxRetryAttempts to 9",
        "new GrpcChannelOptions { MaxRetryAttempts = 9, ServiceConfig = "
    )]
    public async Task AttemptsFixMatchesThePolicyAndTheChannel(string title, string expected)
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            Source(RetryTestSource.Method("new HedgingPolicy { MaxAttempts = 9 }", Idempotent)),
            proto: RetryTestSource.Proto
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));

        // Act
        var updated = await ApplyFixAsync(document, diagnostic, title);

        // Assert
        Assert.Equal(DiagnosticIds.CappedRetryAttempts, diagnostic.Id);
        Assert.NotNull(updated);
        Assert.Contains(expected, (await updated.GetTextAsync()).ToString());
        Assert.Empty(await AnalyzeAsync(updated));
    }

    [Fact]
    public async Task RaisedLimitKeepsTheLayoutOfTheOptions()
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            """
            using Grpc.Net.Client;
            using Grpc.Net.Client.Configuration;

            GrpcChannel.ForAddress("https://localhost", new()
            {
                // Policies
                ServiceConfig = new()
                {
                    MethodConfigs =
                    {
                        new MethodConfig
                        {
                            Names = { NAME },
                            HedgingPolicy = new() { MaxAttempts = 9 },
                        },
                    },
                },
            });
            """.Replace("NAME", Idempotent),
            proto: RetryTestSource.Proto,
            kind: OutputKind.ConsoleApplication
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));

        // Act
        var updated = await ApplyFixAsync(document, diagnostic, "Set MaxRetryAttempts to 9");

        // Assert
        Assert.NotNull(updated);
        Assert.Contains(
            "{\n    MaxRetryAttempts = 9,\n    // Policies\n    ServiceConfig = new()\n",
            (await updated.GetTextAsync()).ToString()
        );
        Assert.Empty(await AnalyzeAsync(updated));
    }

    private static string Source(string method) =>
        RetryTestSource
            .Wrap(method)
            .Replace(
                "private static int Attempts()",
                "private const string Service = \"safety.testing.Greeter\";\n    private const string Rpc = \"saveHello\";\n    private static int Attempts()"
            );
}
