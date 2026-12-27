using System.Threading.Tasks;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class ClientProvenanceTests
{
    [Theory]
    [InlineData(
        "private readonly Greeter.GreeterClient _client = client ?? throw new ArgumentNullException(nameof(client));",
        "_client",
        true
    )]
    [InlineData("private Greeter.GreeterClient Client { get; } = client;", "Client", true)]
    [InlineData(
        "private Greeter.GreeterClient Client { get; } = client ?? throw new ArgumentNullException(nameof(client));",
        "this.Client",
        true
    )]
    [InlineData(
        "private readonly Greeter.GreeterClient _client = client ?? new Greeter.GreeterClient(GrpcChannel.ForAddress(\"https://localhost\"));",
        "_client",
        false
    )]
    [InlineData("public Greeter.GreeterClient Client { get; set; } = client;", "Client", false)]
    [InlineData("public Greeter.GreeterClient Client { get; init; } = client;", "Client", false)]
    [InlineData("private Greeter.GreeterClient Client => client;", "Client", false)]
    public async Task InjectedClientIsFollowedThroughReadOnlyMembers(
        string member,
        string receiver,
        bool resolved
    )
    {
        // Arrange
        var test = CreateTest(receiver, resolved, "", member, "(Greeter.GreeterClient client)");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("_client = client ?? throw new ArgumentNullException(nameof(client));", true)]
    [InlineData("ArgumentNullException.ThrowIfNull(client); _client = client;", true)]
    [InlineData("_client = client ?? Fallback();", false)]
    public async Task ConstructorNullGuardKeepsTheInjectedClient(string assignment, bool resolved)
    {
        // Arrange
        var members = $$"""
            private readonly Greeter.GreeterClient _client;

            public ForwardingService(Greeter.GreeterClient client) { {{assignment}} }

            private static Greeter.GreeterClient Fallback() => null;
            """;
        var test = CreateTest("_client", resolved, "", members, "");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("provider.GetRequiredService<Greeter.GreeterClient>()")]
    [InlineData("provider.GetService<Greeter.GreeterClient>()")]
    public async Task ServiceProviderReturnsTheRegisteredClient(string receiver)
    {
        // Arrange
        var test = CreateTest(receiver, true, "", "", "(IServiceProvider provider)");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(
        "private readonly Greeter.GreeterClient _client = client ?? throw new ArgumentNullException(nameof(client));",
        "_client"
    )]
    [InlineData("private Greeter.GreeterClient Client { get; } = client;", "Client")]
    public async Task ResolvedMemberInheritsContextPropagationInStrictMode(
        string member,
        string receiver
    )
    {
        // Arrange
        var test = CreateTest(
            receiver,
            false,
            ".EnableCallContextPropagation()",
            member,
            "(Greeter.GreeterClient client)"
        );
        test.Configure("grpc_safety.strict = true");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    private static GrpcAnalyzerTest CreateTest(
        string receiver,
        bool reports,
        string extension,
        string members,
        string constructor
    )
    {
        var call = receiver + ".SayHello(request)";
        var test = new GrpcAnalyzerTest
        {
            TestCode =
                "using Microsoft.Extensions.DependencyInjection;\n"
                + GrpcHandlerSource.Wrap(
                    (reports ? "{|#0:" + call + "|}" : call) + ";",
                    members,
                    constructor: constructor
                ),
        };
        test.AddClientFactoryReferences();
        test.TestState.Sources.Add(
            (
                "Registration.cs",
                $$"""
                using GrpcSafety.Analyzers.Tests.Fixtures;
                using Microsoft.Extensions.DependencyInjection;

                public static class Registration
                {
                    public static void Register(IServiceCollection services) =>
                        services.AddGrpcClient<Greeter.GreeterClient>(){{extension}};
                }
                """
            )
        );
        if (reports)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(DiagnosticDescriptors.MissingDeadlinePropagation).WithLocation(
                    0
                )
            );

        return test;
    }
}
