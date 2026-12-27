using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class ClientSourceTests
{
    private const string Registration = "services.AddGrpcClient<Greeter.GreeterClient>();";

    [Theory]
    [InlineData("private readonly Greeter.GreeterClient _client = CLIENT;", true)]
    [InlineData("private static readonly Greeter.GreeterClient _client = CLIENT;", true)]
    [InlineData("private Greeter.GreeterClient _client { get; } = CLIENT;", true)]
    [InlineData(
        "private readonly Greeter.GreeterClient _client; public Caller() { _client = CLIENT; }",
        true
    )]
    [InlineData(
        "private static readonly Greeter.GreeterClient _client; static Caller() { _client = CLIENT; }",
        true
    )]
    [InlineData(
        "private readonly GrpcChannel _channel = GrpcChannel.ForAddress(\"https://localhost\"); private readonly Greeter.GreeterClient _client; public Caller() { _client = new Greeter.GreeterClient(_channel); }",
        true
    )]
    [InlineData(
        "private readonly CallInvoker _invoker = GrpcChannel.ForAddress(\"https://localhost\").CreateCallInvoker(); private readonly Greeter.GreeterClient _client; public Caller() { _client = new Greeter.GreeterClient(_invoker); }",
        true
    )]
    [InlineData("private Greeter.GreeterClient _client = CLIENT;", false)]
    [InlineData("private Greeter.GreeterClient _client => CLIENT;", false)]
    [InlineData(
        "private readonly Greeter.GreeterClient _client = CLIENT; public Caller(CallInvoker invoker) { _client = new Greeter.GreeterClient(invoker); }",
        false
    )]
    [InlineData(
        "private readonly Greeter.GreeterClient _client; public Caller(CallInvoker invoker) { _client = new Greeter.GreeterClient(invoker); }",
        false
    )]
    public async Task ReadOnlyMemberKeepsTheClientItCreated(string members, bool reports)
    {
        // Arrange
        var test = CreateTest(
            "",
            Class(members.Replace("CLIENT", GrpcTestSource.DirectClient), "_client", reports),
            reports
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("services.AddGrpcClient<Greeter.GreeterClient>(\"orders\");", "\"orders\"", true)]
    [InlineData("services.AddGrpcClient<Greeter.GreeterClient>();", "\"GreeterClient\"", true)]
    [InlineData(
        "const string name = \"orders\"; services.AddGrpcClient<Greeter.GreeterClient>(name);",
        "Name",
        true
    )]
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>(\"orders\"); services.AddGrpcClient<Greeter.GreeterClient>(\"other\").EnableCallContextPropagation();",
        "\"orders\"",
        true
    )]
    [InlineData("services.AddGrpcClient<Greeter.GreeterClient>(\"orders\");", "\"other\"", false)]
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>(\"orders\");",
        "DateTime.UtcNow.ToString()",
        false
    )]
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>(\"orders\"); services.AddGrpcClient<Greeter.GreeterClient>(\"orders\");",
        "\"orders\"",
        false
    )]
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>(\"orders\"); services.AddGrpcClient<Greeter.GreeterClient>(DateTime.UtcNow.ToString());",
        "\"orders\"",
        false
    )]
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>(\"orders\").AddHttpMessageHandler<LimitingHandler>();",
        "\"orders\"",
        false
    )]
    public async Task FactoryClientUsesTheRegistrationWithItsName(
        string registration,
        string name,
        bool reports
    )
    {
        // Arrange
        const string members = """
            private const string Name = "orders";
            private readonly GrpcClientFactory _factory;

            public Caller(GrpcClientFactory factory) { _factory = factory; }
            """;
        var test = CreateTest(
            registration,
            Class(members, $"_factory.CreateClient<Greeter.GreeterClient>({name})", reports),
            reports
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("services.AddGrpcClient<Greeter.GreeterClient>(\"orders\");", true)]
    [InlineData(
        "services.AddGrpcClient<Greeter.GreeterClient>(\"orders\"); services.AddGrpcClient<Greeter.GreeterClient>(\"other\");",
        false
    )]
    public async Task InjectionUsesTheOnlyNamedRegistration(string registration, bool reports)
    {
        // Arrange
        const string members = """
            private readonly Greeter.GreeterClient _client;

            public Caller(Greeter.GreeterClient client) { _client = client; }
            """;
        var test = CreateTest(registration, Class(members, "_client", reports), reports);

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(
        "public static void Map(IEndpointRouteBuilder app) => app.MapGet(\"/\", (Greeter.GreeterClient client) => CALL);",
        true
    )]
    [InlineData(
        "public static void Map(IEndpointRouteBuilder app) => app.MapPost(\"/\", async (string id, Greeter.GreeterClient client) => { await Task.Yield(); return CALLAsync; });",
        true
    )]
    [InlineData(
        "public static void Get([FromServices] Greeter.GreeterClient client) => CALL;",
        true
    )]
    [InlineData("public static void Get(Greeter.GreeterClient client) => CALL;", false)]
    [InlineData(
        "public static void Map() { Action<Greeter.GreeterClient> send = client => CALL; }",
        false
    )]
    [InlineData(
        "public static void Map(IEndpointRouteBuilder app, CallInvoker invoker) => app.MapGet(\"/\", (Greeter.GreeterClient client) => { client = new Greeter.GreeterClient(invoker); CALL; });",
        false
    )]
    public async Task EndpointParametersComeFromTheContainer(string member, bool reports)
    {
        // Arrange
        const string call = "client.SayHello(new HelloRequest())";
        const string asyncCall = "client.SayHelloAsync(new HelloRequest())";
        var body = member
            .Replace("CALLAsync", reports ? "{|#0:" + asyncCall + "|}" : asyncCall)
            .Replace("CALL", reports ? "{|#0:" + call + "|}" : call);
        var test = CreateTest(
            Registration,
            $$"""public static class Endpoints { {{body}} }""",
            reports
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static string Class(string members, string client, bool reports)
    {
        var call = client + ".SayHello(new HelloRequest())";

        return $$"""
            public sealed class Caller
            {
                {{members}}

                public void Send() => {{(reports ? "{|#0:" + call + "|}" : call)}};
            }
            """;
    }

    private static GrpcAnalyzerTest CreateTest(string registration, string source, bool reports)
    {
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using System;
                using System.Net.Http;
                using System.Threading.Tasks;
                using Grpc.Core;
                using Grpc.Net.Client;
                using Grpc.Net.ClientFactory;
                using GrpcSafety.Analyzers.Tests.Fixtures;
                using Microsoft.AspNetCore.Builder;
                using Microsoft.AspNetCore.Mvc;
                using Microsoft.AspNetCore.Routing;
                using Microsoft.Extensions.DependencyInjection;

                public static class Setup
                {
                    public static void Register(IServiceCollection services) { {{registration}} }
                }

                public sealed class LimitingHandler : DelegatingHandler { }

                {{source}}
                """,
        };
        test.AddClientFactoryReferences();
        test.TestState.AdditionalReferences.AddRange([
            MetadataReference.CreateFromFile(typeof(IEndpointRouteBuilder).Assembly.Location),
            MetadataReference.CreateFromFile(
                typeof(EndpointRouteBuilderExtensions).Assembly.Location
            ),
            MetadataReference.CreateFromFile(typeof(IEndpointConventionBuilder).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(RouteData).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(FromServicesAttribute).Assembly.Location),
        ]);
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.MissingDeadline).WithLocation(0)
            );

        return test;
    }
}
