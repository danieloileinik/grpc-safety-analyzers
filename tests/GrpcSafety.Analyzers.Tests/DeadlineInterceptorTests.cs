using System;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using GrpcSafety.Analyzers.Tests.Fixtures;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class DeadlineInterceptorTests
{
    private const string Channel = "GrpcChannel.ForAddress(\"https://localhost\")";
    private const string Registered = "provider.GetRequiredService<Greeter.GreeterClient>()";

    [Theory]
    [InlineData("Limit", ".AddInterceptor<Limit>()")]
    [InlineData("Company.Limit", ".AddInterceptor<Limit>()")]
    [InlineData("Other, Limit", ".AddInterceptor<Limit>(InterceptorScope.Client)")]
    [InlineData("Limit", ".AddInterceptor(() => new Limit())")]
    [InlineData("Limit", ".AddInterceptor(s => s.GetRequiredService<Limit>())")]
    [InlineData("Limit", ".AddInterceptor<Audit>().AddInterceptor<Limit>()")]
    [InlineData("Limit", ".AddInterceptor<StrictLimit>()")]
    public async Task RegisteredInterceptorProtectsTheClient(string setting, string builder)
    {
        // Arrange
        var test = CreateTest($"{Registered}.SayHelloAsync(request);", builder);
        test.Configure($"grpc_safety.deadline_interceptors = {setting}\ngrpc_safety.strict = true");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(Channel + ".Intercept(new Limit())")]
    [InlineData(Channel + ".CreateCallInvoker().Intercept(new Audit(), new Limit())")]
    [InlineData(Channel + ".Intercept(new Limit()).Intercept(new Audit())")]
    [InlineData("invoker")]
    public async Task InterceptedInvokerProtectsTheClient(string invoker)
    {
        // Arrange
        var test = CreateTest(
            $"var limit = new Limit(); var invoker = {Channel}.Intercept(limit); new Greeter.GreeterClient({invoker}).SayHelloAsync(request);"
        );
        test.Configure("grpc_safety.deadline_interceptors = Limit");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(".AddInterceptor<Audit>()", "the interceptor 'Audit' may limit or change calls")]
    [InlineData(".AddInterceptor(() => Create())", "'AddInterceptor' may limit or change calls")]
    [InlineData(
        ".AddInterceptor<Limit>().AddHttpMessageHandler(() => null!)",
        "'AddHttpMessageHandler' may limit or change calls"
    )]
    public async Task OtherInterceptorsStayUnknown(string builder, string obstacle)
    {
        // Arrange
        var test = CreateTest($"{{|#0:{Registered}.SayHelloAsync(request)|}};", builder);
        test.Configure("grpc_safety.deadline_interceptors = Limit");
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.UnresolvedClientSetup)
                .WithLocation(0)
                .WithArguments(obstacle)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("Imit")]
    [InlineData("Other.Limit")]
    [InlineData("limit")]
    [InlineData(", ,")]
    public async Task OnlyWholeNamesMatch(string setting)
    {
        // Arrange
        var test = CreateTest(
            $"{{|#0:{Registered}.SayHelloAsync(request)|}};",
            ".AddInterceptor<Limit>()"
        );
        test.Configure($"grpc_safety.deadline_interceptors = {setting}");
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.UnresolvedClientSetup)
                .WithLocation(0)
                .WithArguments("the interceptor 'Limit' may limit or change calls")
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task ParentCancellationIsNotReportedForAnInterceptedClient()
    {
        // Arrange
        var test = CreateTest(
            $"{Registered}.SayHelloAsync(request);",
            ".AddInterceptor<Limit>()",
            "ServerCallContext context, "
        );
        test.Configure("grpc_safety.deadline_interceptors = Limit");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task InterceptorCanReplaceTheCancellationException()
    {
        // Arrange
        var test = CreateTest(
            $"try {{ await new Greeter.GreeterClient({Channel}.Intercept(new Limit())).SayHelloAsync(request); }} catch (OperationCanceledException) {{ }}"
        );
        test.Configure("grpc_safety.deadline_interceptors = Limit");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RuntimeInterceptorAddsTheDeadline(bool intercept)
    {
        // Arrange
        using var transport = new CaptureTransport();
        using var channel = GrpcChannel.ForAddress(
            "https://localhost",
            new GrpcChannelOptions { HttpHandler = transport }
        );
        var client = new Greeter.GreeterClient(
            intercept ? channel.Intercept(new RuntimeLimit()) : channel.CreateCallInvoker()
        );

        // Act
        await Assert.ThrowsAsync<RpcException>(() =>
            client.SayHelloAsync(new HelloRequest()).ResponseAsync
        );

        // Assert
        Assert.Equal(intercept, Assert.Single(transport.Timeouts));
    }

    private static GrpcAnalyzerTest CreateTest(
        string body,
        string builder = "",
        string parameters = ""
    )
    {
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using System;
                using System.Threading.Tasks;
                using Company;
                using Grpc.Core;
                using Grpc.Core.Interceptors;
                using Grpc.Net.Client;
                using Grpc.Net.ClientFactory;
                using GrpcSafety.Analyzers.Tests.Fixtures;
                using Microsoft.Extensions.DependencyInjection;

                public static class Caller
                {
                    public static void Register(IServiceCollection services)
                    {
                        services.AddGrpcClient<Greeter.GreeterClient>(){{builder}};
                    }

                    public static async Task RunAsync({{parameters}}IServiceProvider provider, HelloRequest request)
                    {
                        await Task.Yield();
                        {{body}}
                    }

                    private static Interceptor Create() => new Limit();
                }

                namespace Company
                {
                    public class Limit : Interceptor;
                    public sealed class StrictLimit : Limit;
                    public sealed class Audit : Interceptor;
                }
                """,
        };
        test.AddClientFactoryReferences();
        test.DisabledDiagnostics.Remove(DiagnosticIds.UnresolvedClientSetup);
        return test;
    }

    private sealed class RuntimeLimit : Interceptor
    {
        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            TRequest request,
            ClientInterceptorContext<TRequest, TResponse> context,
            AsyncUnaryCallContinuation<TRequest, TResponse> continuation
        ) =>
            continuation(
                request,
                new(
                    context.Method,
                    context.Host,
                    context.Options.WithDeadline(DateTime.UtcNow.AddSeconds(5))
                )
            );
    }
}
