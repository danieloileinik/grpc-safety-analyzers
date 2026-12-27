using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class StreamingCallTests
{
    [Theory]
    [InlineData(
        "var call = {|#0:LIST|}; await call.ResponseStream.MoveNext(default); Use(call.ResponseStream.Current);"
    )]
    [InlineData(
        "var call = {|#0:LIST|}; await foreach (var item in call.ResponseStream.ReadAllAsync()) { }"
    )]
    [InlineData("var call = {|#0:LIST|}; await ReadAsync(call.ResponseStream);")]
    [InlineData("var call = {|#0:LIST|}; await call.ResponseHeadersAsync; call.GetStatus();")]
    [InlineData("await foreach (var item in {|#0:LIST|}.ResponseStream.ReadAllAsync()) { }")]
    [InlineData("{|#0:LIST|};")]
    [InlineData("_ = {|#0:LIST|};")]
    [InlineData(
        "var call = {|#0:client.StreamHello()|}; await call.RequestStream.WriteAsync(request); await call.RequestStream.CompleteAsync();"
    )]
    [InlineData(
        "Func<Task> read = async () => { var call = {|#0:LIST|}; await call.ResponseStream.MoveNext(default); }; await read();"
    )]
    public async Task AbandonedStreamIsReported(string body)
    {
        // Arrange
        var test = CreateTest(body);
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.UndisposedStream).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("using var call = LIST; await call.ResponseStream.MoveNext(default);")]
    [InlineData("using (var call = LIST) await call.ResponseStream.MoveNext(default);")]
    [InlineData("var call = LIST; using (call) await call.ResponseStream.MoveNext(default);")]
    [InlineData(
        "var call = LIST; try { await call.ResponseStream.MoveNext(default); } finally { call.Dispose(); }"
    )]
    [InlineData("var call = LIST; call?.Dispose();")]
    [InlineData("var call = LIST; Use(call);")]
    [InlineData("_call = LIST;")]
    [InlineData("var call = LIST; _call = call;")]
    [InlineData(
        "var call = LIST; _ = Task.Run(async () => await call.ResponseStream.MoveNext(default));"
    )]
    [InlineData("var call = LIST; var reader = call.ResponseStream; Use(reader);")]
    [InlineData("var call = LIST; call = LIST; Use(call);")]
    [InlineData("Func<AsyncServerStreamingCall<HelloReply>> open = () => LIST; Use(open);")]
    public async Task DisposedOrSharedStreamIsNotReported(string body)
    {
        // Arrange
        var test = CreateTest(body);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("var reply = await call;")]
    [InlineData("var reply = await call.ResponseAsync.ConfigureAwait(false);")]
    [InlineData(
        "call.RequestStream.WriteOptions = null; await call.RequestStream.WriteAsync(request); await call;"
    )]
    public async Task AwaitedResponseNeedsACompletedStream(string body)
    {
        // Arrange
        var test = CreateTest("using var call = {|#0:client.UploadHello()|}; " + body);
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.IncompleteRequestStream).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("await call.RequestStream.CompleteAsync(); await call;")]
    [InlineData("await SendAsync(call.RequestStream); await call;")]
    [InlineData("await call.RequestStream.WriteAsync(request);")]
    [InlineData("var writer = call.RequestStream; await writer.CompleteAsync(); await call;")]
    [InlineData(
        "Func<Task> send = () => call.RequestStream.CompleteAsync(); await send(); await call;"
    )]
    public async Task CompletedOrUnawaitedStreamIsNotReported(string body)
    {
        // Arrange
        var test = CreateTest("using var call = client.UploadHello(); " + body);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("")]
    [InlineData(
        "private AsyncServerStreamingCall<HelloReply> Open() => client.ListHello(new HelloRequest());"
    )]
    [InlineData(
        "private IAsyncEnumerable<HelloReply> Open() => client.ListHello(new HelloRequest()).ResponseStream.ReadAllAsync();"
    )]
    public async Task ReturnedStreamBelongsToTheCaller(string member)
    {
        // Arrange
        var test = CreateTest("", member);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("using ", true)]
    public async Task TopLevelStatementsShareOneScope(string keyword, bool isDisposed)
    {
        // Arrange
        var call = "client.ListHello(new HelloRequest())";
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using Grpc.Core;
                using Grpc.Net.Client;
                using GrpcSafety.Analyzers.Tests.Fixtures;

                var client = {{GrpcTestSource.DirectClient}};
                {{keyword}}var call = {{(isDisposed ? call : "{|#0:" + call + "|}")}};
                await call.ResponseStream.MoveNext(default);
                """,
        };
        test.TestState.OutputKind = OutputKind.ConsoleApplication;
        test.DisabledDiagnostics.Clear();
        test.DisabledDiagnostics.Add(DiagnosticIds.MissingDeadline);
        if (!isDisposed)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.UndisposedStream).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static GrpcAnalyzerTest CreateTest(string body, string member = "")
    {
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using System;
                using System.Collections.Generic;
                using System.Threading.Tasks;
                using Grpc.Core;
                using GrpcSafety.Analyzers.Tests.Fixtures;

                public sealed class Reader(Greeter.GreeterClient client)
                {
                    private AsyncServerStreamingCall<HelloReply>? _call;

                    public async Task RunAsync(HelloRequest request)
                    {
                        await Task.Yield();
                        {{body.Replace("LIST", "client.ListHello(request)")}}
                    }

                    {{member}}

                    private static Task ReadAsync(IAsyncStreamReader<HelloReply> reader) => Task.CompletedTask;
                    private static Task SendAsync(IClientStreamWriter<HelloRequest> writer) => writer.CompleteAsync();
                    private static void Use(object value) { }
                }
                """,
        };
        test.DisabledDiagnostics.Clear();
        test.DisabledDiagnostics.Add(DiagnosticIds.UnresolvedClientSetup);
        return test;
    }
}
