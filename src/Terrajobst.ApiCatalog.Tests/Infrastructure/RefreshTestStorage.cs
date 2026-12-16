using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Terrajobst.ApiCatalog.Tests;

internal sealed class RefreshTestStorage : HttpMessageHandler
{
    public ConcurrentDictionary<string, byte[]> Blobs { get; } = new();
    public ConcurrentQueue<string> Requests { get; } = new();
    public Func<HttpRequestMessage, Task>? BeforeRequest { get; set; }

    public BlobServiceClient CreateClient()
    {
        var options = new BlobClientOptions {
            Transport = new HttpClientTransport(new HttpClient(this, disposeHandler: false))
        };
        options.Retry.MaxRetries = 0;
        return new BlobServiceClient(new Uri("https://storage.invalid"), options);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath).TrimStart('/');
        Requests.Enqueue($"{request.Method} {path}");
        if (BeforeRequest is not null)
            await BeforeRequest(request);

        if (request.Method == HttpMethod.Put)
        {
            Blobs[path] = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            return CreateResponse(HttpStatusCode.Created, Array.Empty<byte>());
        }

        if (!Blobs.TryGetValue(path, out var bytes))
        {
            var missing = CreateResponse(HttpStatusCode.NotFound, Array.Empty<byte>());
            missing.Headers.Add("x-ms-error-code", "BlobNotFound");
            return missing;
        }

        if (request.Method == HttpMethod.Head)
        {
            var head = CreateResponse(HttpStatusCode.OK, Array.Empty<byte>());
            head.Content.Headers.ContentLength = bytes.Length;
            return head;
        }

        var range = request.Headers.Range?.Ranges.Single();
        if (range is null && request.Headers.TryGetValues("x-ms-range", out var ranges))
            range = RangeHeaderValue.Parse(ranges.Single()).Ranges.Single();

        if (range is null)
            return CreateResponse(HttpStatusCode.OK, bytes);

        var start = (int)(range.From ?? 0);
        var end = (int)Math.Min(range.To ?? bytes.Length - 1, bytes.Length - 1);
        var response = CreateResponse(HttpStatusCode.PartialContent, bytes[start..(end + 1)]);
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
        return response;
    }

    private static HttpResponseMessage CreateResponse(HttpStatusCode status, byte[] bytes)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentLength = bytes.Length;
        response.Headers.ETag = new EntityTagHeaderValue("\"generation\"");
        response.Content.Headers.LastModified = DateTimeOffset.UtcNow;
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        response.Headers.Add("x-ms-blob-type", "BlockBlob");
        response.Headers.Add("x-ms-request-id", Guid.NewGuid().ToString());
        return response;
    }
}

internal sealed class RefreshTestEnvironment : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "RefreshTests";
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = "";
    public string EnvironmentName { get; set; } = Environments.Production;
    public string ContentRootPath { get; set; } = "";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
