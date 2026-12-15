using System.Net;
using Microsoft.Extensions.Options;

namespace Terrajobst.ApiCatalog.ActionsRunner;

internal sealed class ApisOfDotNetWebHookReal : ApisOfDotNetWebHook
{
    private readonly IOptions<ApisOfDotNetWebHookOptions> _options;
    private static readonly HttpClient DefaultClient = new() { Timeout = TimeSpan.FromMinutes(2) };
    private readonly HttpClient _client;
    private readonly Func<TimeSpan, Task> _delay;

    public ApisOfDotNetWebHookReal(IOptions<ApisOfDotNetWebHookOptions> options)
        : this(options, DefaultClient, delay => Task.Delay(delay))
    {
    }

    internal ApisOfDotNetWebHookReal(IOptions<ApisOfDotNetWebHookOptions> options,
                                   HttpClient client,
                                   Func<TimeSpan, Task> delay)
    {
        ThrowIfNull(options);

        _options = options;
        _client = client;
        _delay = delay;
    }

    public override Task InvokeAsync(ApisOfDotNetWebHookSubject subject)
    {
        return InvokeCoreAsync(subject, generationId: null);
    }

    public override Task InvokeAsync(ApisOfDotNetWebHookSubject subject, string generationId)
    {
        if (!Guid.TryParseExact(generationId, "N", out _))
            throw new ArgumentException("Expected a generation ID in GUID N format.", nameof(generationId));

        return InvokeCoreAsync(subject, generationId);
    }

    private async Task InvokeCoreAsync(ApisOfDotNetWebHookSubject subject, string? generationId)
    {
        Console.WriteLine($"Invoking web hook for {subject}...");
        var url = GetWebHookUrl(subject);
        if (generationId is not null)
            url += $"&generationId={Uri.EscapeDataString(generationId)}";

        var secret = _options.Value.ApisOfDotNetWebHookSecret;

        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var content = new StringContent(secret);
                using var response = await _client.PostAsync(url, content);
                Console.WriteLine($"Webhook attempt {attempt}/{maxAttempts} returned: {response.StatusCode}");

                if (response.IsSuccessStatusCode)
                {
                    if (subject == ApisOfDotNetWebHookSubject.ApiCatalog)
                    {
                        var generations = response.Headers.TryGetValues("X-ApiCatalog-Generation", out var values)
                            ? values.ToArray()
                            : Array.Empty<string>();
                        if (response.StatusCode != HttpStatusCode.OK ||
                            generations.Length != 1 ||
                            !Guid.TryParseExact(generations[0], "N", out _) ||
                            (generationId is not null && generations[0] != generationId))
                        {
                            throw new InvalidDataException($"Webhook did not acknowledge catalog activation for generation {generationId ?? "(latest)"}.");
                        }
                        Console.WriteLine($"Activated catalog generation {generations[0]}.");
                    }

                    return;
                }

                var transient = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                                (int)response.StatusCode >= 500;
                if (!transient || attempt == maxAttempts)
                    response.EnsureSuccessStatusCode();
            }
            catch (Exception ex) when (attempt < maxAttempts &&
                                       ex is HttpRequestException { StatusCode: null } or TaskCanceledException)
            {
                Console.WriteLine($"Webhook attempt {attempt}/{maxAttempts} failed: {ex.Message}");
            }

            await _delay(TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)));
        }
    }

    private static string GetWebHookUrl(ApisOfDotNetWebHookSubject subject)
    {
        var blobName = GetBlobName(subject);
        return $"https://apisof.net/webhook?subject={blobName}";
    }

    private static string GetBlobName(ApisOfDotNetWebHookSubject subject)
    {
        switch (subject)
        {
            case ApisOfDotNetWebHookSubject.ApiCatalog:
                return "job.json";
            case ApisOfDotNetWebHookSubject.DesignNotes:
                return "designNotes.dat";
            case ApisOfDotNetWebHookSubject.UsageData:
                return "usageData.dat";
            default:
                throw new ArgumentOutOfRangeException(nameof(subject), subject, null);
        }
    }
}