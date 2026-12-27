using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class ClientSetupTests
{
    private const string Handlers = """

        public sealed class CustomHandler : HttpClientHandler { }
        public sealed class LimitingHandler : DelegatingHandler { }
        """;

    [Theory]
    [InlineData("address")]
    [InlineData("new Uri(address)")]
    [InlineData("address, new GrpcChannelOptions { Credentials = ChannelCredentials.Insecure }")]
    [InlineData("address, new GrpcChannelOptions { MaxReceiveMessageSize = address.Length }")]
    [InlineData("address, new GrpcChannelOptions { HttpHandler = new HttpClientHandler() }")]
    [InlineData(
        "address, new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true } }"
    )]
    [InlineData(
        "address, new GrpcChannelOptions { ServiceConfig = new ServiceConfig { LoadBalancingConfigs = { new RoundRobinConfig() } } }"
    )]
    public async Task OrdinaryChannelRequiresADeadline(string arguments)
    {
        // Arrange
        var test = CreateChannelTest(
            $$"""{|#0:new Greeter.GreeterClient(GrpcChannel.ForAddress({{arguments}})).SayHello(new HelloRequest())|};"""
        );
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.MissingDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("HttpClient = new HttpClient()")]
    [InlineData("HttpHandler = handler")]
    [InlineData("HttpHandler = new CustomHandler()")]
    [InlineData("HttpHandler = new LimitingHandler()")]
    public async Task ChannelWithACustomTransportRemainsUnknown(string option)
    {
        // Arrange
        var test = CreateChannelTest(
            $$"""new Greeter.GreeterClient(GrpcChannel.ForAddress(address, new GrpcChannelOptions { {{option}} })).SayHello(new HelloRequest());"""
        );
        test.Configure("grpc_safety.strict = true");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("(options => options.Address = new Uri(address))")]
    [InlineData(
        "((provider, options) => { var target = provider.GetRequiredService<Uri>(); options.Address = target; })"
    )]
    [InlineData("().AddCallCredentials((context, metadata) => Task.CompletedTask)")]
    [InlineData("().SetHandlerLifetime(TimeSpan.FromMinutes(5))")]
    [InlineData("().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler())")]
    [InlineData(
        "().ConfigurePrimaryHttpMessageHandler(() => { var handler = new HttpClientHandler(); handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true; return handler; })"
    )]
    public async Task OrdinaryRegistrationRequiresADeadline(string registration)
    {
        // Arrange
        var test = CreateFactoryTest(
            $"services.AddGrpcClient<Greeter.GreeterClient>{registration};",
            reports: true
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("(options => options.CallOptionsActions.Add(context => { }))")]
    [InlineData("(options => options.Creator = invoker => new Greeter.GreeterClient(invoker))")]
    [InlineData("(options => Configure(options))")]
    [InlineData("().ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(5))")]
    [InlineData("().AddHttpMessageHandler<LimitingHandler>()")]
    [InlineData("().ConfigurePrimaryHttpMessageHandler<CustomHandler>()")]
    [InlineData("().ConfigurePrimaryHttpMessageHandler(() => new CustomHandler())")]
    public async Task RegistrationThatMayLimitCallsRemainsUnknown(string registration)
    {
        // Arrange
        var test = CreateFactoryTest(
            $"services.AddGrpcClient<Greeter.GreeterClient>{registration};",
            reports: false
        );
        test.Configure("grpc_safety.strict = true");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(
        "host.ConfigureServices((context, collection) => collection.AddGrpcClient<Greeter.GreeterClient>());",
        true
    )]
    [InlineData(
        "host.ConfigureServices(collection => { collection.AddGrpcClient<Greeter.GreeterClient>(); });",
        true
    )]
    [InlineData(
        "if (address.Length > 0) host.ConfigureServices((context, collection) => collection.AddGrpcClient<Greeter.GreeterClient>());",
        false
    )]
    [InlineData(
        "ConfigureServices(collection => collection.AddGrpcClient<Greeter.GreeterClient>());",
        false
    )]
    public async Task HostServicesCallbackIsUnconditional(string registration, bool reports)
    {
        // Arrange
        var test = CreateFactoryTest(registration, reports);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static GrpcAnalyzerTest CreateChannelTest(string body)
    {
        return new GrpcAnalyzerTest
        {
            TestCode =
                "using System.Net.Http;\nusing Grpc.Net.Client.Configuration;\n"
                + GrpcTestSource.Wrap(body, "string address, HttpMessageHandler handler")
                + Handlers,
        };
    }

    private static GrpcAnalyzerTest CreateFactoryTest(string registration, bool reports)
    {
        const string call = "client.SayHello(new HelloRequest())";
        var test = new GrpcAnalyzerTest
        {
            TestCode =
                $$"""
                    using System;
                    using System.Net.Http;
                    using System.Threading.Tasks;
                    using Grpc.Net.ClientFactory;
                    using GrpcSafety.Analyzers.Tests.Fixtures;
                    using Microsoft.Extensions.DependencyInjection;
                    using Microsoft.Extensions.Hosting;

                    public static class Setup
                    {
                        public static void Register(IServiceCollection services, IHostBuilder host, string address)
                        {
                            {{registration}}
                        }

                        private static void Configure(GrpcClientFactoryOptions options) { }
                        private static void ConfigureServices(Action<IServiceCollection> configure) { }
                    }

                    public sealed class Caller(Greeter.GreeterClient client)
                    {
                        public void Send() => {{(reports ? "{|#0:" + call + "|}" : call)}};
                    }
                    """ + Handlers,
        };
        test.AddClientFactoryReferences();
        test.TestState.AdditionalReferences.AddRange([
            MetadataReference.CreateFromFile(typeof(IHostBuilder).Assembly.Location),
            MetadataReference.CreateFromFile(
                typeof(HostingHostBuilderExtensions).Assembly.Location
            ),
            MetadataReference.CreateFromFile(typeof(IConfiguration).Assembly.Location),
        ]);
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.MissingDeadline).WithLocation(0)
            );

        return test;
    }
}
