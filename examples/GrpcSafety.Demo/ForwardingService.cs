using System;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;

namespace GrpcSafety.Demo;

public sealed class ForwardingService : Orders.OrdersBase
{
    public override async Task<OrderReply> ForwardOrder(
        OrderRequest request,
        ServerCallContext context
    )
    {
        using var channel = GrpcChannel.ForAddress("https://localhost:5001");
        var client = new Orders.OrdersClient(channel);

#if FIXED_EXAMPLES
        return await client.GetInvoiceAsync(
            request,
            deadline: context.Deadline,
            cancellationToken: context.CancellationToken
        );
#else
        await client.GetInvoiceAsync(request); // GRPC002
        return await client.GetInvoiceAsync(request, deadline: context.Deadline); // GRPC005
#endif
    }

    private static async Task<OrderReply> ForwardWithReserve(
        Orders.OrdersClient client,
        OrderRequest request,
        ServerCallContext context
    )
    {
#if FIXED_EXAMPLES
        var deadline =
            context.Deadline == DateTime.MaxValue
                ? context.Deadline
                : context.Deadline.AddMilliseconds(-100);
#else
        var deadline = context.Deadline.AddMilliseconds(-100);
#endif
        return await client.GetInvoiceAsync(
            request,
            deadline: deadline, // GRPC009
            cancellationToken: context.CancellationToken
        );
    }

    private static async Task<OrderReply> ForwardWithTimeout(
        OrderRequest request,
        ServerCallContext context
    )
    {
        using var channel = GrpcChannel.ForAddress("https://localhost:5001");
        var client = new Orders.OrdersClient(channel);
        var timeout = DateTime.UtcNow.AddSeconds(5);

#if FIXED_EXAMPLES
        await Task.Delay(100, context.CancellationToken);
#else
        await Task.Delay(100); // GRPC019
#endif

        return await client.GetInvoiceAsync(
            request,
#if FIXED_EXAMPLES
            deadline: timeout < context.Deadline ? timeout : context.Deadline,
#else
            deadline: timeout, // GRPC014
#endif
            cancellationToken: context.CancellationToken
        );
    }
}
