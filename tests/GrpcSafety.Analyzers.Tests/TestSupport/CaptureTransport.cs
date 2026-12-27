using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace GrpcSafety.Analyzers.Tests.TestSupport;

// Fails every call with Unavailable and records whether it carried a deadline.
internal sealed class CaptureTransport : HttpMessageHandler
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
