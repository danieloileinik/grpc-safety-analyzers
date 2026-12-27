using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Xunit;
using static GrpcSafety.Analyzers.Tests.TestSupport.CodeFixRunner;

namespace GrpcSafety.Analyzers.Tests;

public sealed class DeadlineCodeFixTests
{
    private const string Loop = "while (true) { CALL }";

    [Theory]
    [InlineData(
        "context.Deadline.AddSeconds(-1)",
        "context.Deadline == DateTime.MaxValue ? context.Deadline : context.Deadline.AddSeconds(-1)"
    )]
    [InlineData(
        "context.Deadline - TimeSpan.FromSeconds(1)",
        "context.Deadline == DateTime.MaxValue ? context.Deadline : context.Deadline - TimeSpan.FromSeconds(1)"
    )]
    [InlineData(
        "parent.AddSeconds(-1).AddMinutes(-1)",
        "parent == DateTime.MaxValue ? parent : parent.AddSeconds(-1).AddMinutes(-1)"
    )]
    [InlineData("(DateTime?)context.Deadline.AddSeconds(-1)", null)]
    public Task ShiftedDeadlineKeepsAnAbsentParent(string deadline, string? expected) =>
        VerifyAsync(
            DiagnosticIds.ShiftedParentDeadline,
            "var parent = context.Deadline;",
            $"await client.SayHelloAsync(request, deadline: {deadline}, cancellationToken: token);",
            expected is null ? null : $"deadline: {expected}, cancellationToken"
        );

    [Fact]
    public Task ShiftIsGuardedInTheInitializerOfALocal() =>
        VerifyAsync(
            DiagnosticIds.ShiftedParentDeadline,
            "var limit = context.Deadline.AddSeconds(-1);",
            "await client.SayHelloAsync(request, deadline: limit, cancellationToken: token);",
            "var limit = context.Deadline == DateTime.MaxValue ? context.Deadline : context.Deadline.AddSeconds(-1);"
        );

    [Theory]
    [InlineData(
        "var limit = DateTime.UtcNow.AddSeconds(5);",
        "client.SayHelloAsync(request, deadline: limit)",
        "client.SayHelloAsync(request, deadline: DateTime.UtcNow.AddSeconds(5))"
    )]
    [InlineData(
        "var now = DateTime.UtcNow; var limit = now.AddSeconds(5);",
        "client.SayHelloAsync(request, deadline: limit)",
        "client.SayHelloAsync(request, deadline: DateTime.UtcNow.AddSeconds(5))"
    )]
    [InlineData(
        "var now = DateTime.UtcNow;",
        "client.SayHelloAsync(request, deadline: now.AddSeconds(5))",
        "client.SayHelloAsync(request, deadline: DateTime.UtcNow.AddSeconds(5))"
    )]
    [InlineData(
        "var limit = DateTime.UtcNow + TimeSpan.FromSeconds(5);",
        "client.SayHelloAsync(request, deadline: limit.AddSeconds(1))",
        "client.SayHelloAsync(request, deadline: (DateTime.UtcNow + TimeSpan.FromSeconds(5)).AddSeconds(1))"
    )]
    [InlineData(
        "var options = new CallOptions(deadline: DateTime.UtcNow.AddSeconds(5));",
        "client.SayHelloAsync(request, options)",
        "client.SayHelloAsync(request, new CallOptions(deadline: DateTime.UtcNow.AddSeconds(5)))"
    )]
    [InlineData(
        "",
        "client.SayHelloAsync(request, deadline: Limit)",
        "client.SayHelloAsync(request, deadline: DateTime.UtcNow.AddSeconds(5))"
    )]
    [InlineData("", "client.SayHelloAsync(request, deadline: Settings.Limit)", null)]
    public Task ReusedDeadlineMovesIntoTheCall(string setup, string call, string? expected) =>
        VerifyAsync(
            DiagnosticIds.ReusedDeadline,
            setup,
            Loop.Replace("CALL", $"await {call};"),
            expected is null ? null : $"await {expected};",
            inHandler: false
        );

    [Theory]
    [InlineData("limit", "limit < context.Deadline ? limit : context.Deadline")]
    [InlineData(
        "DateTime.UtcNow.AddSeconds(5)",
        "new DateTime(Math.Min(DateTime.UtcNow.AddSeconds(5).Ticks, context.Deadline.Ticks), DateTimeKind.Utc)"
    )]
    [InlineData(
        "DateTime.UtcNow + TimeSpan.FromSeconds(5)",
        "new DateTime(Math.Min((DateTime.UtcNow + TimeSpan.FromSeconds(5)).Ticks, context.Deadline.Ticks), DateTimeKind.Utc)"
    )]
    [InlineData("(DateTime?)limit", null)]
    public Task OwnDeadlineIsLimitedByTheParent(string deadline, string? expected) =>
        VerifyAsync(
            DiagnosticIds.UnboundedChildDeadline,
            "var limit = DateTime.UtcNow.AddSeconds(5);",
            $"await client.SayHelloAsync(request, deadline: {deadline}, cancellationToken: token);",
            expected is null ? null : $"deadline: {expected}, cancellationToken"
        );

    private static async Task VerifyAsync(
        string id,
        string setup,
        string statement,
        string? expected,
        bool inHandler = true
    )
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(workspace, Source(setup, statement, inHandler));
        var diagnostic = Assert.Single(await AnalyzeAsync(document));

        // Act
        var updated = await ApplyFixAsync(document, diagnostic);

        // Assert
        Assert.Equal(id, diagnostic.Id);
        if (expected is null)
        {
            Assert.Null(updated);
            return;
        }

        Assert.NotNull(updated);
        Assert.Contains(expected, (await updated.GetTextAsync()).ToString());
        Assert.Empty(await AnalyzeAsync(updated));
    }

    private static string Source(string setup, string statement, bool inHandler) =>
        $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Grpc.Core;
            using Grpc.Net.Client;
            using GrpcSafety.Analyzers.Tests.Fixtures;

            public sealed class Service
            {
                private static readonly DateTime Limit = DateTime.UtcNow.AddSeconds(5);

                public async Task RunAsync(HelloRequest request{{(
                inHandler ? ", ServerCallContext context" : ""
            )}})
                {
                    {{(inHandler ? "var token = context.CancellationToken;" : "")}}
                    var client = {{GrpcTestSource.DirectClient}};
                    {{setup}}
                    {{statement}}
                }
            }

            public static class Settings
            {
                private const int Seconds = 5;
                public static readonly DateTime Limit = DateTime.UtcNow.AddSeconds(Seconds);
            }
            """;
}
