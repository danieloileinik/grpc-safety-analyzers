using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class InformationalRuleTests
{
    private const string Bounded =
        "DateTime.UtcNow.AddSeconds(5) < context.Deadline ? DateTime.UtcNow.AddSeconds(5) : context.Deadline";

    [Theory]
    [InlineData("deadline: {|#0:DateTime.UtcNow.AddSeconds(5)|}, cancellationToken: TOKEN")]
    [InlineData(
        "new CallOptions(deadline: {|#0:DateTime.UtcNow.AddSeconds(5)|}, cancellationToken: TOKEN)"
    )]
    [InlineData("deadline: {|#0:LIMIT|}, cancellationToken: TOKEN")]
    public async Task ChildDeadlineThatIgnoresTheParentIsReported(string arguments)
    {
        // Arrange
        var test = CreateHandlerTest(arguments);
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.UnboundedChildDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("deadline: context.Deadline, cancellationToken: TOKEN")]
    [InlineData("deadline: " + Bounded + ", cancellationToken: TOKEN")]
    [InlineData("deadline: LoadDeadline(), cancellationToken: TOKEN")]
    public async Task BoundedOrUnknownChildDeadlineIsNotReported(string arguments)
    {
        // Arrange
        var test = CreateHandlerTest(arguments);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task DeadlineOutsideOfAHandlerHasNoParent()
    {
        // Arrange
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcTestSource.Wrap(
                $"{GrpcTestSource.DirectClient}.SayHello(new HelloRequest(), deadline: DateTime.UtcNow.AddSeconds(5));"
            ),
        };
        test.DisabledDiagnostics.Clear();

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("new Greeter.GreeterClient(channel)", "the origin of the channel is unknown")]
    [InlineData("new Greeter.GreeterClient(invoker)", "the call invoker may intercept calls")]
    [InlineData("client", "no matching registration of 'GreeterClient' was found in this project")]
    [InlineData("GetClient()", "the client is created in an unsupported way")]
    [InlineData(
        "new Greeter.GreeterClient(GrpcChannel.ForAddress(\"https://localhost\", options))",
        "the channel options are not a literal"
    )]
    [InlineData(
        "new Greeter.GreeterClient(GrpcChannel.ForAddress(\"https://localhost\", new GrpcChannelOptions { HttpHandler = handler }))",
        "the channel option 'HttpHandler' may limit calls or has a runtime value"
    )]
    public async Task UnresolvedSetupExplainsTheObstacle(string client, string obstacle)
    {
        // Arrange
        var test = CreateSetupTest(client, "");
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
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>().AddInterceptor<Audit>();",
        "the interceptor 'Audit' may limit or change calls"
    )]
    [InlineData(
        "if (services.Count > 0) services.AddGrpcClient<Greeter.GreeterClient>();",
        "the registration may not always run"
    )]
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>(o => o.InterceptorRegistrations.Clear());",
        "the factory options set more than the address"
    )]
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>(); services.AddGrpcClient<Greeter.GreeterClient>();",
        "'GreeterClient' is registered more than once"
    )]
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>(); services.AddSingleton<Greeter.GreeterClient>();",
        "another registration competes for 'GreeterClient'"
    )]
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>(); services.ConfigureAll<GrpcClientFactoryOptions>(o => { });",
        "'ConfigureAll' can change every client"
    )]
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>().ConfigureChannel(o => o.HttpHandler = Load());",
        "the channel option 'HttpHandler' may limit calls or has a runtime value"
    )]
    public async Task UnresolvedRegistrationExplainsTheObstacle(string setup, string obstacle)
    {
        // Arrange
        var test = CreateSetupTest("client", setup);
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
    [InlineData("deadline: DateTime.UtcNow.AddSeconds(5)")]
    [InlineData("deadline: LoadDeadline()")]
    public async Task ExplicitDeadlineNeedsNoClientSetup(string argument)
    {
        // Arrange
        var test = CreateSetupTest("client", "", argument);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static GrpcAnalyzerTest CreateHandlerTest(string arguments)
    {
        var test = new GrpcAnalyzerTest
        {
            TestCode = GrpcHandlerSource.Wrap(
                $"var limit = DateTime.UtcNow.AddSeconds(5); {GrpcTestSource.DirectClient}.SayHello(request, "
                    + arguments
                        .Replace("TOKEN", "context.CancellationToken")
                        .Replace("LIMIT", "limit")
                    + ");",
                "private static DateTime LoadDeadline() => throw new NotSupportedException();"
            ),
        };
        test.DisabledDiagnostics.Clear();
        return test;
    }

    private static GrpcAnalyzerTest CreateSetupTest(
        string client,
        string setup,
        string? argument = null
    )
    {
        var call = argument is null
            ? $"{{|#0:{client}.SayHello(new HelloRequest())|}}"
            : $"{client}.SayHello(new HelloRequest(), {argument})";
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using System;
                using System.Net.Http;
                using Grpc.Core;
                using Grpc.Core.Interceptors;
                using Grpc.Net.Client;
                using Grpc.Net.ClientFactory;
                using GrpcSafety.Analyzers.Tests.Fixtures;
                using Microsoft.Extensions.DependencyInjection;

                public sealed class Audit : Interceptor;

                public sealed class Sender(
                    Greeter.GreeterClient client,
                    GrpcChannel channel,
                    CallInvoker invoker,
                    GrpcChannelOptions options,
                    HttpMessageHandler handler
                )
                {
                    public void Send() => {{call}};

                    public static void Configure(IServiceCollection services)
                    {
                        {{setup}}
                    }

                    private static HttpMessageHandler Load() => throw new NotSupportedException();
                    private static DateTime LoadDeadline() => throw new NotSupportedException();
                    private static Greeter.GreeterClient GetClient() => throw new NotSupportedException();
                }
                """,
        };
        test.AddClientFactoryReferences();
        test.DisabledDiagnostics.Clear();
        return test;
    }
}
