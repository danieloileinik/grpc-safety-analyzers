using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using GrpcSafety.Analyzers.Tests.Fixtures;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class UnreachableCancellationHandlerTests
{
    private const string Setup =
        "var client = "
        + GrpcTestSource.DirectClient
        + "; using var stream = client.ListHello(request);";
    private const string Handler = " catch ({|#0:OperationCanceledException|}) { }";

    [Theory]
    [InlineData("try { await client.SayHelloAsync(request, cancellationToken: token); }" + Handler)]
    [InlineData("try { await client.SayHelloAsync(request).ConfigureAwait(false); }" + Handler)]
    [InlineData("try { client.SayHello(request); Use(1); }" + Handler)]
    [InlineData(
        "try { var call = client.SayHelloAsync(request); await call.ResponseAsync; }" + Handler
    )]
    [InlineData(
        "try { await foreach (var item in stream.ResponseStream.ReadAllAsync(token)) { } }"
            + Handler
    )]
    [InlineData("try { while (await stream.ResponseStream.MoveNext(token)) { } }" + Handler)]
    [InlineData(
        "try { await client.SayHelloAsync(request); } catch ({|#0:TaskCanceledException|}) { }"
    )]
    [InlineData(
        "try { await client.SayHelloAsync(request); } catch ({|#0:OperationCanceledException|} e) when (token.IsCancellationRequested) { Use(e); }"
    )]
    [InlineData(
        "try { await client.SayHelloAsync(request); }" + Handler + " catch (Exception) { }"
    )]
    [InlineData(
        "try { await client.SayHelloAsync(request); Action later = () => token.ThrowIfCancellationRequested(); Use(later); }"
            + Handler
    )]
    public async Task HandlerAroundGrpcCallsIsReported(string statement)
    {
        // Arrange
        var test = CreateTest(Setup, statement);
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.UnreachableCancellationHandler).WithLocation(
                0
            )
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(
        "try { await client.SayHelloAsync(request); await Task.Delay(1, token); } catch (OperationCanceledException) { }"
    )]
    [InlineData(
        "try { await client.SayHelloAsync(request); await Task.Yield(); } catch (OperationCanceledException) { }"
    )]
    [InlineData(
        "try { client.SayHello(request); Use(token); } catch (OperationCanceledException) { }"
    )]
    [InlineData(
        "try { client.SayHello(request); token.ThrowIfCancellationRequested(); } catch (OperationCanceledException) { }"
    )]
    [InlineData(
        "try { client.SayHello(request); throw new OperationCanceledException(); } catch (OperationCanceledException) { }"
    )]
    [InlineData(
        "try { await client.SayHelloAsync(request).ResponseAsync.WaitAsync(token); } catch (OperationCanceledException) { }"
    )]
    [InlineData(
        "try { await client.SayHelloAsync(request); } catch (OperationCanceledException) { } catch (RpcException) { }"
    )]
    [InlineData("try { await client.SayHelloAsync(request); } catch (Exception) { }")]
    [InlineData(
        "try { try { client.SayHello(request); } catch (RpcException) { } } catch (OperationCanceledException) { }"
    )]
    [InlineData("try { Use(1); } catch (OperationCanceledException) { }")]
    [InlineData(
        "try { await unknown.SayHelloAsync(request); } catch (OperationCanceledException) { }"
    )]
    public async Task ReachableOrHandledCancellationIsNotReported(string statement)
    {
        // Arrange
        var test = CreateTest(Setup, statement);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("false", true)]
    [InlineData("true", false)]
    [InlineData("Enabled()", false)]
    public async Task ChannelOptionControlsTheException(string value, bool reports)
    {
        // Arrange
        var test = CreateTest(
            "var client = new Greeter.GreeterClient(GrpcChannel.ForAddress(\"https://localhost\", new GrpcChannelOptions { ThrowOperationCanceledOnCancellation = "
                + value
                + " }));",
            "try { await client.SayHelloAsync(request); }"
                + (reports ? Handler : " catch (OperationCanceledException) { }")
        );
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(
                    DiagnosticDescriptors.UnreachableCancellationHandler
                ).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeThrowsTheConfiguredException(bool throwOperationCanceled)
    {
        // Arrange
        using var transport = new PendingTransport();
        using var channel = GrpcChannel.ForAddress(
            "https://localhost",
            new GrpcChannelOptions
            {
                HttpHandler = transport,
                ThrowOperationCanceledOnCancellation = throwOperationCanceled,
            }
        );
        var client = new Greeter.GreeterClient(channel);
        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        // Act
        var error = await Record.ExceptionAsync(() =>
            client.SayHelloAsync(new HelloRequest(), cancellationToken: source.Token).ResponseAsync
        );

        // Assert
        if (throwOperationCanceled)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.Equal(StatusCode.Cancelled, Assert.IsType<RpcException>(error).StatusCode);
    }

    private static GrpcAnalyzerTest CreateTest(string setup, string statement)
    {
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using System;
                using System.Threading;
                using System.Threading.Tasks;
                using Grpc.Core;
                using Grpc.Net.Client;
                using GrpcSafety.Analyzers.Tests.Fixtures;

                public static class Caller
                {
                    public static async Task RunAsync(Greeter.GreeterClient unknown, HelloRequest request, CancellationToken token)
                    {
                        {{setup}}
                        {{statement}}
                    }

                    private static bool Enabled() => true;
                    private static void Use(object value) { }
                    private static void Use(CancellationToken token) { }
                }
                """,
        };
        test.DisabledDiagnostics.AddRange([
            DiagnosticIds.MissingDeadline,
            DiagnosticIds.BlockingCall,
        ]);
        return test;
    }

    // Never answers, so only cancellation can finish the call.
    private sealed class PendingTransport : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }
}
