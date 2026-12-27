using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class BlockingCallTests
{
    private const string Blocking =
        "client.SayHello(new HelloRequest(), deadline: DateTime.UtcNow.AddSeconds(5))";

    private const string Invoker =
        "invoker.BlockingUnaryCall(method, null, new CallOptions(deadline: DateTime.UtcNow.AddSeconds(5)), new HelloRequest())";

    [Theory]
    [InlineData("async Task Send() { await Task.Yield(); CALL; }", Blocking, "SayHelloAsync")]
    [InlineData("async Task Send() { await Task.Yield(); CALL; }", Invoker, "AsyncUnaryCall")]
    [InlineData(
        "void Send() { Func<Task> send = async () => { await Task.Yield(); CALL; }; }",
        Blocking,
        "SayHelloAsync"
    )]
    [InlineData(
        "void Send() { async Task Inner() { await Task.Yield(); CALL; } _ = Inner(); }",
        Blocking,
        "SayHelloAsync"
    )]
    public async Task BlockingCallInAsyncFunctionIsReported(
        string member,
        string call,
        string alternative
    )
    {
        // Arrange
        var test = CreateTest(member.Replace("CALL", "{|#0:" + call + "|}"));
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.BlockingCall)
                .WithLocation(0)
                .WithArguments(alternative)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("void Send() { CALL; }")]
    [InlineData("Task Send() { CALL; return Task.CompletedTask; }")]
    [InlineData("async Task Send() { await Task.Yield(); Action send = () => CALL; }")]
    [InlineData("async Task Send() { await Task.Yield(); void Inner() { CALL; } Inner(); }")]
    [InlineData("async Task Send() { await Task.Yield(); lock (client) { CALL; } }")]
    [InlineData(
        "async Task Send() { await client.SayHelloAsync(new HelloRequest(), deadline: DateTime.UtcNow.AddSeconds(5)); }"
    )]
    public async Task CallThatCannotBeAwaitedIsNotReported(string member)
    {
        // Arrange
        var test = CreateTest(member.Replace("CALL", Blocking));

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task ProgramEntryPointIsNotReported()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = $"""
                using System;
                using System.Threading.Tasks;
                using Grpc.Net.Client;
                using GrpcSafety.Analyzers.Tests.Fixtures;

                await Task.Yield();
                var client = {GrpcTestSource.DirectClient};
                {Blocking};
                """,
        };
        test.TestState.OutputKind = OutputKind.ConsoleApplication;

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static GrpcAnalyzerTest CreateTest(string member) =>
        new()
        {
            TestCode = $$"""
                using System;
                using System.Threading.Tasks;
                using Grpc.Core;
                using Grpc.Net.Client;
                using GrpcSafety.Analyzers.Tests.Fixtures;

                public sealed class Sender(
                    Greeter.GreeterClient client,
                    CallInvoker invoker,
                    Method<HelloRequest, HelloReply> method
                )
                {
                    public {{member}}
                }
                """,
        };
}
