using Grpc.Net.Client;
using Grpc.Net.Client.Configuration;

namespace GrpcSafety.Demo;

public static class RetryPolicies
{
    public static GrpcChannel CreateChannel() =>
        GrpcChannel.ForAddress(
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
                                new MethodName
                                {
                                    Service = "demo.orders.Orders",
                                    Method = "GetInvoice",
                                },
                            },
#if FIXED_EXAMPLES
                            HedgingPolicy = new HedgingPolicy { MaxAttempts = 2 },
#else
                            HedgingPolicy = new HedgingPolicy { MaxAttempts = 1 }, // GRPC016
#endif
                        },
#if !FIXED_EXAMPLES
                        new MethodConfig // GRPC017
                        {
                            HedgingPolicy = new HedgingPolicy { MaxAttempts = 2 },
                        },
#endif
                    },
                },
            }
        );
}
