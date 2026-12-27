using System;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using GrpcSafety.Analyzers.Tests.Fixtures;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using ProtoBuf.Grpc;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Configuration;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class CodeFirstTests
{
    private const string Relative = "DateTime.UtcNow.AddSeconds(5)";
    private const string Direct =
        "GrpcChannel.ForAddress(\"https://localhost\").CreateGrpcService<IEcho>()";

    [Service("test.Echo")]
    public interface IEcho
    {
        ValueTask<HelloReply> PingAsync(HelloRequest request, CallContext context = default);
    }

    [Theory]
    [InlineData("CLIENT.PingAsync(request)")]
    [InlineData("CLIENT.PingAsync(request, default)")]
    [InlineData("CLIENT.PingAsync(request, CallContext.Default)")]
    [InlineData("CLIENT.PingAsync(request, new CallOptions())")]
    [InlineData("CLIENT.PingAsync(request, new CallContext(new CallOptions()))")]
    [InlineData("CLIENT.PingAsync(request, token)")]
    [InlineData("CLIENT.WatchAsync(request)")]
    [InlineData(
        "GrpcChannel.ForAddress(\"https://localhost\").CreateCallInvoker().CreateGrpcService<IEcho>().PingAsync(request)"
    )]
    public async Task ClientCallWithoutDeadlineIsReported(string call)
    {
        // Arrange
        var test = CreateTest("{|#0:" + call.Replace("CLIENT", Direct) + "|};");
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.MissingDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("CLIENT.PingAsync(request, new CallOptions(deadline: " + Relative + "))")]
    [InlineData(
        "CLIENT.PingAsync(request, new CallContext(new CallOptions(deadline: " + Relative + ")))"
    )]
    [InlineData("CLIENT.PingAsync(request, context)")]
    [InlineData("CLIENT.StatusAsync(request)")]
    [InlineData("service.PingAsync(request)")]
    [InlineData("GetService().PingAsync(request)")]
    [InlineData("new Echo().PingAsync(request)")]
    [InlineData("((IEcho)new Echo()).PingAsync(request)")]
    public async Task ProtectedOrLocalCallIsNotReported(string call)
    {
        // Arrange
        var test = CreateTest(
            call.Replace("CLIENT", Direct) + ";",
            parameters: call.EndsWith(", context)") ? ", CallContext context" : ""
        );
        test.Configure("grpc_safety.strict = true");
        test.DisabledDiagnostics.Clear();

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData(Relative + ".ToLocalTime()", "GRPC006")]
    [InlineData("DateTime.UtcNow", "GRPC008")]
    public async Task RejectedDeadlineIsReported(string deadline, string id)
    {
        // Arrange
        var test = CreateTest(
            $"{Direct}.PingAsync(request, new CallOptions(deadline: {{|#0:{deadline}|}}));"
        );
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(id, DiagnosticSeverity.Warning).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("services.AddCodeFirstGrpcClient<IEcho>();", "GRPC001")]
    [InlineData(
        "services.AddCodeFirstGrpcClient<IEcho>(o => o.Address = new Uri(\"https://localhost\"));",
        "GRPC001"
    )]
    [InlineData("services.AddCodeFirstGrpcClient<IEcho>(\"echo\", o => { });", "GRPC001")]
    [InlineData(
        "services.AddGrpcClient<IEcho>().ConfigureCodeFirstGrpcClient<IEcho>();",
        "GRPC001"
    )]
    [InlineData("services.AddCodeFirstGrpcClient<IEcho>().EnableCallContextPropagation();", null)]
    [InlineData("services.AddSingleton<IEcho, Echo>();", null)]
    [InlineData("", null)]
    public async Task InjectedInterfaceNeedsAClientRegistration(string setup, string? id)
    {
        // Arrange
        var call = "service.PingAsync(request)";
        var test = CreateTest((id is null ? call : "{|#0:" + call + "|}") + ";", setup);
        test.Configure("grpc_safety.strict = true");
        if (id is null)
            test.DisabledDiagnostics.Clear();
        else
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(id, DiagnosticSeverity.Warning).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Theory]
    [InlineData("CLIENT.PingAsync(request)", "GRPC002")]
    [InlineData(
        "CLIENT.PingAsync(request, new CallOptions(deadline: context.Deadline))",
        "GRPC005"
    )]
    [InlineData(
        "CLIENT.PingAsync(request, new CallOptions(deadline: context.CallOptions.Deadline))",
        "GRPC005"
    )]
    [InlineData(
        "CLIENT.PingAsync(request, new CallOptions(deadline: context.ServerCallContext!.Deadline))",
        "GRPC005"
    )]
    [InlineData("CLIENT.PingAsync(request, context.CancellationToken)", "GRPC002")]
    [InlineData("CLIENT.PingAsync(request, context)", null)]
    [InlineData("CLIENT.PingAsync(request, context.CallOptions)", null)]
    [InlineData(
        "CLIENT.PingAsync(request, new CallContext(this, context.ServerCallContext!))",
        null
    )]
    public async Task ServerMethodForwardsItsContext(string call, string? id)
    {
        // Arrange
        call = call.Replace("CLIENT", Direct);
        var test = CreateTest(
            (id is null ? call : "{|#0:" + call + "|}") + ";",
            parameters: ", CallContext context"
        );
        if (id is not null)
            test.ExpectedDiagnostics.Add(
                new DiagnosticResult(id, DiagnosticSeverity.Warning).WithLocation(0)
            );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task StreamingSettingCoversAsyncEnumerable()
    {
        // Arrange
        var test = CreateTest($"{Direct}.WatchAsync(request);");
        test.Configure("grpc_safety.require_streaming_deadline = false");

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task DefaultRetryPolicyNeedsAnOverallDeadline()
    {
        // Arrange
        var channel = $"GrpcChannel.ForAddress(\"https://localhost\", {RetryCallSource.Options()})";
        var test = CreateTest($"{{|#0:{channel}.CreateGrpcService<IEcho>().PingAsync(request)|}};");
        test.ExpectedDiagnostics.Add(
            new DiagnosticResult(DiagnosticDescriptors.RetryWithoutDeadline).WithLocation(0)
        );

        // Act
        var verification = test.RunAsync();

        // Assert
        await verification;
    }

    [Fact]
    public async Task RuntimeSendsOnlyAnExplicitDeadline()
    {
        // Arrange
        using var transport = new CaptureTransport();
        using var channel = GrpcChannel.ForAddress(
            "https://localhost",
            new GrpcChannelOptions { HttpHandler = transport }
        );
        var client = channel.CreateGrpcService<IEcho>();
        var options = new CallOptions(deadline: DateTime.UtcNow.AddSeconds(30));

        // Act
        await Assert.ThrowsAsync<RpcException>(() => client.PingAsync(new()).AsTask());
        await Assert.ThrowsAsync<RpcException>(() =>
            client.PingAsync(new(), CancellationToken.None).AsTask()
        );
        await Assert.ThrowsAsync<RpcException>(() => client.PingAsync(new(), options).AsTask());

        // Assert
        Assert.Equal([false, false, true], transport.Timeouts);
    }

    private static GrpcAnalyzerTest CreateTest(
        string body,
        string setup = "",
        string parameters = ""
    )
    {
        var test = new GrpcAnalyzerTest
        {
            TestCode = $$"""
                using System;
                using System.Collections.Generic;
                using System.Threading;
                using System.Threading.Tasks;
                using Grpc.Core;
                using Grpc.Net.Client;
                using Grpc.Net.Client.Configuration;
                using GrpcSafety.Analyzers.Tests.Fixtures;
                using Microsoft.Extensions.DependencyInjection;
                using ProtoBuf.Grpc;
                using ProtoBuf.Grpc.Client;
                using ProtoBuf.Grpc.ClientFactory;

                [ProtoBuf.Grpc.Configuration.Service]
                public interface IEcho
                {
                    ValueTask<HelloReply> PingAsync(HelloRequest request, CallContext context = default);
                    ValueTask<HelloReply> StatusAsync(HelloRequest request);
                    IAsyncEnumerable<HelloReply> WatchAsync(HelloRequest request, CallContext context = default);
                }

                public sealed class Echo : IEcho
                {
                    public ValueTask<HelloReply> PingAsync(HelloRequest request, CallContext context = default) => default;
                    public ValueTask<HelloReply> StatusAsync(HelloRequest request) => default;
                    public IAsyncEnumerable<HelloReply> WatchAsync(HelloRequest request, CallContext context = default) => null!;
                }

                public sealed class Caller(IEcho service)
                {
                    public void Send(HelloRequest request, CancellationToken token{{parameters}})
                    {
                        {{body}}
                    }

                    public static void Configure(IServiceCollection services)
                    {
                        {{setup}}
                    }

                    private static IEcho GetService() => new Echo();
                }
                """,
        };
        test.AddCodeFirstReferences();
        return test;
    }
}
