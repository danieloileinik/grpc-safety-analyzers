using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Configuration;
using GrpcSafety.Analyzers.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class DeadlineRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuppressedMissingContextAddsNoDeadlineToHedgedCalls(bool setDeadline)
    {
        // Arrange
        using var transport = new CaptureTransport();
        var services = new ServiceCollection();
        services
            .AddGrpcClient<Greeter.GreeterClient>(options =>
                options.Address = new Uri("https://localhost")
            )
            .ConfigurePrimaryHttpMessageHandler(() => transport)
            .EnableCallContextPropagation(options => options.SuppressContextNotFoundErrors = true)
            .ConfigureChannel(options =>
                options.ServiceConfig = new ServiceConfig
                {
                    MethodConfigs =
                    {
                        new MethodConfig
                        {
                            Names = { MethodName.Default },
                            HedgingPolicy = new HedgingPolicy
                            {
                                MaxAttempts = 2,
                                NonFatalStatusCodes = { StatusCode.Unavailable },
                            },
                        },
                    },
                }
            );
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<Greeter.GreeterClient>();
        DateTime? deadline = setDeadline ? DateTime.UtcNow.AddSeconds(30) : null;

        // Act
        using var call = client.SayHelloAsync(new HelloRequest(), deadline: deadline);
        var error = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);

        // Assert
        Assert.Equal(StatusCode.Unavailable, error.StatusCode);
        var timeouts = transport.Timeouts.ToArray();
        Assert.Equal(2, timeouts.Length);
        Assert.All(timeouts, timeout => Assert.Equal(setDeadline, timeout));
    }

    [Fact]
    public async Task SingleNamedRegistrationServesInjectedClients()
    {
        // Arrange
        using var transport = new CaptureTransport();
        var services = new ServiceCollection();
        services
            .AddGrpcClient<Greeter.GreeterClient>(
                "orders",
                options => options.Address = new Uri("https://localhost")
            )
            .ConfigurePrimaryHttpMessageHandler(() => transport);
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<Greeter.GreeterClient>();

        // Act
        using var call = client.SayHelloAsync(new HelloRequest());
        await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);

        // Assert
        Assert.Single(transport.Timeouts);
    }

    [Fact]
    public void ShiftingTheMissingParentDeadlineIsRejected()
    {
        // Arrange
        using var channel = GrpcChannel.ForAddress("https://localhost");
        var client = new Greeter.GreeterClient(channel);
        var missingParentDeadline = DateTime.MaxValue;

        // Act
        var error = Assert.Throws<InvalidOperationException>(() =>
            client.SayHello(new HelloRequest(), deadline: missingParentDeadline.AddSeconds(-1))
        );

        // Assert
        Assert.Contains("DateTimeKind.Utc", error.Message);
    }

    [Fact]
    public void NonUtcDeadlineIsRejectedBeforeTransport()
    {
        // Arrange
        using var transport = new CaptureTransport();
        using var channel = GrpcChannel.ForAddress(
            "https://localhost",
            new GrpcChannelOptions { HttpHandler = transport }
        );
        var client = new Greeter.GreeterClient(channel);

        // Act
        var error = Assert.Throws<InvalidOperationException>(() =>
            client.SayHello(new HelloRequest(), deadline: new DateTime(2030, 1, 1))
        );

        // Assert
        Assert.Contains("DateTimeKind.Utc", error.Message);
        Assert.Empty(transport.Timeouts);
    }

    private sealed class CaptureTransport : HttpMessageHandler
    {
        public ConcurrentQueue<bool> Timeouts { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Timeouts.Enqueue(request.Headers.Contains("grpc-timeout"));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = HttpVersion.Version20,
                Content = new ByteArrayContent([]),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            response.Headers.Add("grpc-status", "14");
            return Task.FromResult(response);
        }
    }
}
