using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class ReusedDeadlineTests
{
    private const string Relative = "DateTime.UtcNow.AddSeconds(5)";

    [Theory]
    [InlineData("static readonly DateTime Limit = " + Relative + ";", "deadline: {|#0:Limit|}")]
    [InlineData(
        "static DateTime Limit { get; } = DateTimeOffset.UtcNow.AddSeconds(5).UtcDateTime;",
        "deadline: {|#0:Limit|}"
    )]
    [InlineData(
        "static readonly DateTime Limit = TimeProvider.System.GetUtcNow().AddSeconds(5).UtcDateTime;",
        "deadline: {|#0:Limit|}"
    )]
    [InlineData(
        "static readonly DateTime Start = DateTime.UtcNow;",
        "deadline: {|#0:Start.AddSeconds(5)|}"
    )]
    [InlineData(
        "static readonly CallOptions Options = new(deadline: " + Relative + ");",
        "options: {|#0:Options|}"
    )]
    public async Task StaticDeadlineIsReported(string member, string argument)
    {
        // Arrange
        var test = CreateTest(
            $"{GrpcTestSource.DirectClient}.SayHelloAsync(new HelloRequest(), {argument});",
            member
        );
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.ReusedDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("Start.Add(Elapsed())", false)]
    [InlineData("Late", true)]
    public async Task RuntimeOffsetCanRefreshAStaticClock(string deadline, bool reports)
    {
        // Arrange
        var test = CreateTest(
            $"{Call(reports ? $"{{|#0:{deadline}|}}" : deadline)};",
            "static readonly DateTime Start = DateTime.UtcNow; static readonly DateTime Late = DateTime.UtcNow.Add(Elapsed());"
        );
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.ReusedDeadline).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("static DateTime Limit => " + Relative + ";")]
    [InlineData("static readonly DateTime Limit = new(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);")]
    [InlineData("readonly DateTime Limit = " + Relative + ";")]
    [InlineData("static DateTime Limit = " + Relative + ";")]
    [InlineData("static readonly DateTime Limit = DateTime.MaxValue;", true)]
    public async Task OtherMembersAreNotReported(string member, bool isMissing = false)
    {
        // Arrange
        var call =
            $"{GrpcTestSource.DirectClient}.SayHelloAsync(new HelloRequest(), deadline: Limit)";
        var test = CreateTest(isMissing ? "{|#0:" + call + "|};" : call + ";", member);
        if (isMissing)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.MissingDeadline).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("while (true) { CALL; }")]
    [InlineData("for (;;) { CALL; }")]
    [InlineData("do { CALL; } while (true);")]
    [InlineData("while (!token.IsCancellationRequested) { CALL; }")]
    [InlineData("while (await timer.WaitForNextTickAsync(token)) { CALL; }")]
    [InlineData(
        "while (await timer.WaitForNextTickAsync(token)) { foreach (var n in new int[2]) { CALL; break; } }"
    )]
    [InlineData("while (true) { Func<int> next = () => { return 1; }; CALL; }")]
    [InlineData("while (true) { try { CALL; } catch (RpcException) { continue; } }")]
    public async Task DeadlineBeforeAnEndlessLoopIsReported(string loop)
    {
        // Arrange
        var test = CreateTest(
            $"var limit = {Relative}; " + loop.Replace("CALL", Call("{|#0:limit|}"))
        );
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.ReusedDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("while (true) { try { CALL; return; } catch (RpcException) { } }")]
    [InlineData("while (true) { CALL; if (token.IsCancellationRequested) break; }")]
    [InlineData("while (true) { switch (1) { case 1: CALL; goto done; } } done: ;")]
    [InlineData("while (!token.IsCancellationRequested && DateTime.UtcNow < limit) { CALL; }")]
    [InlineData("for (var i = 0; i < 3; i++) { CALL; }")]
    [InlineData("foreach (var item in new int[3]) { CALL; }")]
    [InlineData("while (true) { limit = DateTime.UtcNow.AddSeconds(5); CALL; }")]
    [InlineData("while (true) { var next = DateTime.UtcNow.AddSeconds(5); NEXT; }")]
    [InlineData("while (true) { Action send = () => CALL; send(); }")]
    [InlineData("CALL; CALL;")]
    [InlineData(
        "using var source = new CancellationTokenSource(5000); while (!source.IsCancellationRequested) { CALL; }"
    )]
    [InlineData("var start = DateTime.UtcNow; while (true) { OFFSET; }")]
    public async Task FiniteOrRefreshedDeadlineIsNotReported(string body)
    {
        // Arrange
        var test = CreateTest(
            $"var limit = {Relative}; "
                + body.Replace("CALL", Call("limit"))
                    .Replace("NEXT", Call("next"))
                    .Replace("OFFSET", Call("start.Add(Elapsed())"))
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("while (true) client.SayHello(new HelloRequest(), deadline: {|#0:limit|});", true)]
    [InlineData("client.SayHello(new HelloRequest(), deadline: limit);", false)]
    public async Task TopLevelStatementsShareOneScope(string statement, bool reports)
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = $"""
                using System;
                using Grpc.Net.Client;
                using GrpcSafety.Analyzers.Tests.Fixtures;

                var client = {GrpcTestSource.DirectClient};
                var limit = {Relative};
                {statement}
                """,
        };
        test.TestState.OutputKind = OutputKind.ConsoleApplication;
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.ReusedDeadline).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static string Call(string deadline) =>
        $"client.SayHelloAsync(new HelloRequest(), deadline: {deadline})";

    private static GrpcAnalyzerTest CreateTest(string body, string member = "") =>
        new()
        {
            TestCode = $$"""
                using System;
                using System.Threading;
                using System.Threading.Tasks;
                using Grpc.Core;
                using Grpc.Net.Client;
                using GrpcSafety.Analyzers.Tests.Fixtures;

                public sealed class Worker
                {
                    {{member}}

                    private static TimeSpan Elapsed() => TimeSpan.Zero;

                    public async Task RunAsync(PeriodicTimer timer, CancellationToken token)
                    {
                        await Task.Yield();
                        var client = {{GrpcTestSource.DirectClient}};
                        {{body}}
                    }
                }
                """,
        };
}
