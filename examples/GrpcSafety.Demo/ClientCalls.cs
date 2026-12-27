using System;
using System.Threading;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Configuration;

namespace GrpcSafety.Demo;

public static class ClientCalls
{
    public static void CallWithoutDeadline(OrderRequest request)
    {
        using var channel = GrpcChannel.ForAddress("https://localhost:5001");
        var client = new Orders.OrdersClient(channel);

#if FIXED_EXAMPLES
        client.GetInvoice(request, deadline: DateTime.UtcNow.AddSeconds(5));
#else
        client.GetInvoice(request); // GRPC001
#endif
    }

    public static void CallWithLocalClock(OrderRequest request)
    {
        using var channel = GrpcChannel.ForAddress("https://localhost:5001");
        var client = new Orders.OrdersClient(channel);

#if FIXED_EXAMPLES
        client.GetInvoice(request, deadline: DateTime.UtcNow.AddSeconds(5));
#else
        client.GetInvoice(request, deadline: DateTime.Now.AddSeconds(5)); // GRPC006
#endif
    }

    public static void CallWithOptions(OrderRequest request, CancellationToken token)
    {
        using var channel = GrpcChannel.ForAddress("https://localhost:5001");
        var client = new Orders.OrdersClient(channel);
        var options = new CallOptions(deadline: DateTime.UtcNow.AddSeconds(5));

#if FIXED_EXAMPLES
        options = options.WithCancellationToken(token);
#else
        options.WithCancellationToken(token); // GRPC007
#endif
        client.GetInvoice(request, options);
    }

    public static void CallWithRelativeDeadline(OrderRequest request)
    {
        using var channel = GrpcChannel.ForAddress("https://localhost:5001");
        var client = new Orders.OrdersClient(channel);

#if FIXED_EXAMPLES
        client.GetInvoice(request, deadline: DateTime.UtcNow.AddSeconds(5));
#else
        client.GetInvoice(request, deadline: DateTime.UtcNow.AddSeconds(-1)); // GRPC008
#endif
    }

    public static void CallWithHedging(OrderRequest request)
    {
        using var channel = GrpcChannel.ForAddress(
            "https://localhost:5001",
            new GrpcChannelOptions
            {
                ServiceConfig = new ServiceConfig
                {
                    MethodConfigs =
                    {
                        new MethodConfig
                        {
                            Names =
                            {
#if FIXED_EXAMPLES
                                new MethodName
                                {
                                    Service = "demo.orders.Orders",
                                    Method = "GetInvoice",
                                }
#else
                                MethodName.Default
#endif
                            },
                            HedgingPolicy = new HedgingPolicy { MaxAttempts = 2 },
                        },
                    },
                },
            }
        );
        var client = new Orders.OrdersClient(channel);

#if FIXED_EXAMPLES
        client.ChargeCard(request, deadline: DateTime.UtcNow.AddSeconds(5));
        client.GetInvoice(request, deadline: DateTime.UtcNow.AddSeconds(5));
#else
        client.ChargeCard(request, deadline: DateTime.UtcNow.AddSeconds(5)); // GRPC003
        client.GetInvoice(request); // GRPC004
#endif
    }
}
