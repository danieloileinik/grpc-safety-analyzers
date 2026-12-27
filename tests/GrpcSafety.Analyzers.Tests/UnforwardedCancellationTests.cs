using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class UnforwardedCancellationTests
{
    [Theory]
    [InlineData("await {|#0:Task.Delay(1)|};", "Delay")]
    [InlineData("await {|#0:LoadAsync(1)|};", "LoadAsync")]
    [InlineData("await {|#0:FindAsync<int>(1)|};", "FindAsync")]
    [InlineData(
        "await {|#0:File.ReadAllTextAsync(\"file\")|}.ConfigureAwait(false);",
        "ReadAllTextAsync"
    )]
    [InlineData("await foreach (var item in {|#0:StreamAsync()|}) { }", "StreamAsync")]
    [InlineData("var tasks = new[] { 1 }.Select(n => {|#0:LoadAsync(n)|});", "LoadAsync")]
    [InlineData("try { await {|#0:LoadAsync(1)|}; } finally { await LoadAsync(2); }", "LoadAsync")]
    public async Task OmittedTokenIsReported(string body, string method)
    {
        // Arrange
        var test = CreateTest(body);
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.UnforwardedCancellation)
                .WithLocation(0)
                .WithArguments(method)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("await LoadAsync(1, context.CancellationToken);")]
    [InlineData("await LoadAsync(1, CancellationToken.None);")]
    [InlineData("await LoadAsync(1, default);")]
    [InlineData("await PlainAsync();")]
    [InlineData("await HiddenAsync(1);")]
    [InlineData("Load(1);")]
    [InlineData("_ = Task.Run(() => LoadAsync(1));")]
    [InlineData("try { } catch (Exception) { await LoadAsync(1); }")]
    [InlineData("try { } finally { await LoadAsync(1); }")]
    [InlineData("Func<CancellationToken, Task> load = token => LoadAsync(1); await load(default);")]
    [InlineData("await responseStream.WriteAsync(new HelloReply());")]
    public async Task IntentionalOrImpossibleForwardingIsNotReported(string body)
    {
        // Arrange
        var test = CreateTest(body);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("HelloRequest request")]
    [InlineData("ServerCallContext context, CancellationToken token")]
    public async Task OtherMethodsAreNotReported(string parameters)
    {
        // Arrange
        var test = CreateTest(
            "await Task.Yield();",
            $"async Task Run({parameters}) => await LoadAsync(1);"
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static GrpcAnalyzerTest CreateTest(string body, string members = "")
    {
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using System;
                using System.Collections.Generic;
                using System.IO;
                using System.Linq;
                using System.Threading;
                using System.Threading.Tasks;
                using Grpc.Core;
                using GrpcSafety.Analyzers.Tests.Fixtures;

                public sealed class Service : Greeter.GreeterBase
                {
                    public override async Task ListHello(HelloRequest request, IServerStreamWriter<HelloReply> responseStream, ServerCallContext context)
                    {
                        await Task.Yield();
                        {{body}}
                    }

                    {{members}}

                    private static Task LoadAsync(int id, CancellationToken token = default) => Task.CompletedTask;
                    private static Task<T> FindAsync<T>(T id) => Task.FromResult(id);
                    private static Task<T> FindAsync<T>(T id, CancellationToken token) => Task.FromResult(id);
                    private static Task HiddenAsync(int id) => Task.CompletedTask;
                    private static Task HiddenAsync(string id, CancellationToken token) => Task.CompletedTask;
                    private static Task PlainAsync() => Task.CompletedTask;
                    private static void Load(int id, CancellationToken token = default) { }
                    private static IAsyncEnumerable<int> StreamAsync(CancellationToken token = default) => null!;
                }
                """,
        };
        test.DisabledDiagnostics.Clear();
        return test;
    }
}
