using System.Net;
using Microsoft.Extensions.Options;
using Terrajobst.ApiCatalog.ActionsRunner;

namespace Terrajobst.ApiCatalog.Tests;

public class ApisOfDotNetWebHookTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task RejectedNotification_FailsWithoutRetry(HttpStatusCode status)
    {
        using var handler = new NotificationHandler(_ => Task.FromResult(new HttpResponseMessage(status)));
        using var client = new HttpClient(handler);
        var delays = new List<TimeSpan>();
        var sender = CreateSender(client, delays);

        await Assert.ThrowsAsync<HttpRequestException>(() => sender.InvokeAsync(ApisOfDotNetWebHookSubject.ApiCatalog));

        Assert.Equal(1, handler.Attempts);
        Assert.Empty(delays);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task TransientRejection_StopsAfterThreeAttempts(HttpStatusCode status)
    {
        using var handler = new NotificationHandler(_ => Task.FromResult(new HttpResponseMessage(status)));
        using var client = new HttpClient(handler);
        var delays = new List<TimeSpan>();
        var sender = CreateSender(client, delays);

        await Assert.ThrowsAsync<HttpRequestException>(() => sender.InvokeAsync(ApisOfDotNetWebHookSubject.ApiCatalog));

        Assert.Equal(3, handler.Attempts);
        Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, delays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableEndpointOrTimeout_StopsAfterThreeAttempts(bool timeout)
    {
        using var handler = new NotificationHandler(_ => throw (timeout
            ? new TaskCanceledException("Timed out.")
            : new HttpRequestException("Endpoint unavailable.")));
        using var client = new HttpClient(handler);
        var delays = new List<TimeSpan>();
        var sender = CreateSender(client, delays);

        if (timeout)
            await Assert.ThrowsAsync<TaskCanceledException>(() => sender.InvokeAsync(ApisOfDotNetWebHookSubject.ApiCatalog));
        else
            await Assert.ThrowsAsync<HttpRequestException>(() => sender.InvokeAsync(ApisOfDotNetWebHookSubject.ApiCatalog));

        Assert.Equal(3, handler.Attempts);
        Assert.Equal(2, delays.Count);
    }

    [Fact]
    public async Task TransientFailureThenActivation_SucceedsWithMatchingGeneration()
    {
        var generationId = Guid.NewGuid().ToString("N");
        var attempts = 0;
        using var handler = new NotificationHandler(async request =>
        {
            Assert.Contains($"generationId={generationId}", request.RequestUri!.Query);
            Assert.Equal("secret", await request.Content!.ReadAsStringAsync());
            if (++attempts == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Add("X-ApiCatalog-Generation", generationId);
            return response;
        });
        using var client = new HttpClient(handler);
        var delays = new List<TimeSpan>();
        var sender = CreateSender(client, delays);

        await sender.InvokeAsync(ApisOfDotNetWebHookSubject.ApiCatalog, generationId);

        Assert.Equal(2, handler.Attempts);
        Assert.Single(delays);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("different-generation")]
    public async Task MissingOrWrongActivationAcknowledgment_Fails(string? acknowledgedGeneration)
    {
        using var handler = new NotificationHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (acknowledgedGeneration is not null)
                response.Headers.Add("X-ApiCatalog-Generation", acknowledgedGeneration);
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var sender = CreateSender(client, new List<TimeSpan>());

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            sender.InvokeAsync(ApisOfDotNetWebHookSubject.ApiCatalog, Guid.NewGuid().ToString("N")));

        Assert.Equal(1, handler.Attempts);
    }

    [Theory]
    [InlineData(ApisOfDotNetWebHookSubject.ApiCatalog)]
    [InlineData(ApisOfDotNetWebHookSubject.DesignNotes)]
    [InlineData(ApisOfDotNetWebHookSubject.UsageData)]
    public async Task SubjectOnlyEntryPoint_RemainsSupported(ApisOfDotNetWebHookSubject subject)
    {
        using var handler = new NotificationHandler(request =>
        {
            Assert.DoesNotContain("generationId", request.RequestUri!.Query);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (subject == ApisOfDotNetWebHookSubject.ApiCatalog)
                response.Headers.Add("X-ApiCatalog-Generation", Guid.NewGuid().ToString("N"));
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);

        await CreateSender(client, new List<TimeSpan>()).InvokeAsync(subject);

        Assert.Equal(1, handler.Attempts);
    }

    [Fact]
    public async Task AcceptedWithoutDurableTracking_IsNotReportedAsActivation()
    {
        var generationId = Guid.NewGuid().ToString("N");
        using var handler = new NotificationHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Accepted);
            response.Headers.Add("X-ApiCatalog-Generation", generationId);
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CreateSender(client, new List<TimeSpan>()).InvokeAsync(ApisOfDotNetWebHookSubject.ApiCatalog, generationId));
    }

    [Fact]
    public async Task SubjectOnlyCatalogNotification_AlsoRequiresActivationIdentity()
    {
        using var handler = new NotificationHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CreateSender(client, new List<TimeSpan>()).InvokeAsync(ApisOfDotNetWebHookSubject.ApiCatalog));
    }

    private static ApisOfDotNetWebHookReal CreateSender(HttpClient client, List<TimeSpan> delays)
    {
        return new ApisOfDotNetWebHookReal(
            Options.Create(new ApisOfDotNetWebHookOptions { ApisOfDotNetWebHookSecret = "secret" }),
            client,
            delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });
    }

    private sealed class NotificationHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            return send(request);
        }
    }
}
