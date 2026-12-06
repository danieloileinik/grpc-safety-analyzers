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
}
