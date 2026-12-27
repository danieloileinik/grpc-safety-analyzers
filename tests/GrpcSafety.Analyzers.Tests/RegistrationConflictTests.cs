using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class RegistrationConflictTests
{
    [Theory]
    [InlineData(
        "services.AddOptions<GrpcClientFactoryOptions>(\"GreeterClient\").Configure(options => options.CallOptionsActions.Add(context => { }));"
    )]
    [InlineData("services.ConfigureOptions<DeadlineSetup>();")]
    [InlineData("services.ConfigureOptions(typeof(DeadlineSetup));")]
    [InlineData("services.ConfigureOptions(new DeadlineSetup());")]
    [InlineData(
        "services.AddSingleton<IConfigureOptions<GrpcClientFactoryOptions>, DeadlineSetup>();"
    )]
    [InlineData(
        "services.AddSingleton(typeof(IConfigureOptions<GrpcClientFactoryOptions>), typeof(DeadlineSetup));"
    )]
    [InlineData(
        "services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<GrpcClientFactoryOptions>, DeadlineSetup>());"
    )]
    [InlineData("services.ConfigureAll<HttpClientFactoryOptions>(options => { });")]
    [InlineData(
        "services.ConfigureHttpClientDefaults(builder => builder.AddHttpMessageHandler<LimitingHandler>());"
    )]
    [InlineData(
        "services.ConfigureHttpClientDefaults(builder => { builder.SetHandlerLifetime(TimeSpan.FromMinutes(1)); builder.AddHttpMessageHandler<LimitingHandler>(); });"
    )]
    [InlineData("services.ConfigureHttpClientDefaults(ConfigureBuilder);")]
    public async Task SettingsForEveryClientMayAddADeadline(string setup)
    {
        // Arrange
        var test = CreateTest(setup, reports: false);
        test.Configure("grpc_safety.strict = true");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("services.AddOptions<OtherOptions>().Configure(options => { });")]
    [InlineData("services.ConfigureOptions<OtherSetup>();")]
    [InlineData("services.AddSingleton<IConfigureOptions<OtherOptions>, OtherSetup>();")]
    [InlineData(
        "services.ConfigureHttpClientDefaults(builder => builder.SetHandlerLifetime(TimeSpan.FromMinutes(1)));"
    )]
    [InlineData("services.ConfigureHttpClientDefaults(builder => { });")]
    public async Task UnrelatedSettingsKeepTheRegistrationResolved(string setup)
    {
        // Arrange
        var test = CreateTest(setup, reports: true);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(
        "services.AddScoped<object>(provider => new Caller(provider.GetRequiredService<Greeter.GreeterClient>()));"
    )]
    [InlineData(
        "services.AddScoped(typeof(object), provider => new Caller(provider.GetRequiredService<Greeter.GreeterClient>()));"
    )]
    [InlineData(
        "services.Add(ServiceDescriptor.Scoped<object>(provider => new Caller(provider.GetRequiredService<Greeter.GreeterClient>())));"
    )]
    [InlineData(
        "services.AddSingleton<object>(provider => new object[0].Where(x => x != null).Where(x => x != null).Where(x => x != null).Where(x => x != null).Where(x => x != null).Where(x => x != null).Where(x => x != null).Where(x => x != null).Where(x => x != null).Where(x => x != null).Where(x => x != null).Where(x => x != null).ToArray());"
    )]
    public async Task ConsumingTheClientDoesNotReplaceItsRegistration(string setup)
    {
        // Arrange
        var test = CreateTest(setup, reports: true);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(
        "ServiceDescriptor descriptor = ServiceDescriptor.Transient<Greeter.GreeterClient>(provider => null); services.Add(descriptor);"
    )]
    [InlineData(
        "services.TryAddEnumerable(new[] { ServiceDescriptor.Transient(typeof(Greeter.GreeterClient), provider => null) });"
    )]
    [InlineData(
        "services.Replace(new ServiceDescriptor(typeof(Greeter.GreeterClient), provider => null, ServiceLifetime.Transient));"
    )]
    [InlineData("services.RemoveAll<Greeter.GreeterClient>();")]
    public async Task CompetingDescriptorMakesTheClientUnknown(string setup)
    {
        // Arrange
        var test = CreateTest(setup, reports: false);
        test.Configure("grpc_safety.strict = true");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static GrpcAnalyzerTest CreateTest(string setup, bool reports)
    {
        const string call = "client.SayHello(new HelloRequest())";
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using System;
                using System.Linq;
                using System.Net.Http;
                using Grpc.Net.ClientFactory;
                using GrpcSafety.Analyzers.Tests.Fixtures;
                using Microsoft.Extensions.DependencyInjection;
                using Microsoft.Extensions.DependencyInjection.Extensions;
                using Microsoft.Extensions.Http;
                using Microsoft.Extensions.Options;

                public static class Setup
                {
                    public static void Register(IServiceCollection services)
                    {
                        services.AddGrpcClient<Greeter.GreeterClient>();
                        {{setup}}
                    }

                    private static void ConfigureBuilder(IHttpClientBuilder builder) { }
                }

                public sealed class Caller(Greeter.GreeterClient client)
                {
                    public void Send() => {{(reports ? "{|#0:" + call + "|}" : call)}};
                }

                public sealed class DeadlineSetup : IConfigureNamedOptions<GrpcClientFactoryOptions>
                {
                    public void Configure(GrpcClientFactoryOptions options) { }
                    public void Configure(string name, GrpcClientFactoryOptions options) { }
                }

                public sealed class OtherOptions { }
                public sealed class OtherSetup : IConfigureOptions<OtherOptions>
                {
                    public void Configure(OtherOptions options) { }
                }

                public sealed class LimitingHandler : DelegatingHandler { }
                """,
        };
        test.AddClientFactoryReferences();
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.MissingDeadline).WithLocation(0)
            );

        return test;
    }
}
