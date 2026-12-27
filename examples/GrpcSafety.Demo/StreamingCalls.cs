using System;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;

namespace GrpcSafety.Demo;

public static class StreamingCalls
{
    public static async Task<string> ReadFirstOrder(
        Orders.OrdersClient client,
        OrderRequest request,
        CancellationToken token
    )
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
#if FIXED_EXAMPLES
        using var call = client.WatchOrders(request, deadline: deadline);
#else
        var call = client.WatchOrders(request, deadline: deadline); // GRPC020
#endif

        return await call.ResponseStream.MoveNext(token)
            ? call.ResponseStream.Current.ToString()
            : string.Empty;
    }

    public static async Task<OrderReply> ImportOrder(
        Orders.OrdersClient client,
        OrderRequest request
    )
    {
        using var call = client.ImportOrders(deadline: DateTime.UtcNow.AddSeconds(5)); // GRPC021
        await call.RequestStream.WriteAsync(request);
#if FIXED_EXAMPLES
        await call.RequestStream.CompleteAsync();
#endif

        return await call;
    }
}
