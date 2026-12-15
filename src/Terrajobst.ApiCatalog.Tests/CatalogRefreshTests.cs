using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ApisOfDotNet.Controllers;
using ApisOfDotNet.Services;
using ApisOfDotNet.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Terrajobst.ApiCatalog.ActionsRunner;

namespace Terrajobst.ApiCatalog.Tests;

public sealed class CatalogRefreshTests : IDisposable
{
    private readonly RefreshTestStorage _storage = new();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("apisof-refresh-");
    private readonly CatalogService _service;
    private readonly byte[] _catalog;
    private readonly byte[] _suffixTree;
    private int _generationNumber;

    public CatalogRefreshTests()
    {
        _service = new CatalogService(new BlobStorageService(_storage.CreateClient()),
                                      new RefreshTestEnvironment(),
                                      NullLogger<CatalogService>.Instance,
                                      _directory.FullName);
        using var catalogStream = new MemoryStream();
        new CatalogBuilder().Build(catalogStream);
        _catalog = catalogStream.ToArray();
        using var suffixStream = new MemoryStream();
        using (var compressed = new DeflateStream(suffixStream, CompressionLevel.Optimal, leaveOpen: true))
            new SuffixTreeBuilder().WriteSuffixTree(compressed);
        _suffixTree = suffixStream.ToArray();
    }

    [Fact]
    public async Task Webhook_AcknowledgesGenerationOnlyAfterActivation()
    {
        var job = PublishGeneration();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.BeforeRequest = async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("suffixtree.dat.deflate"))
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var controller = CreateController();
        var refresh = controller.Post("job.json", job.GenerationId);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(refresh.IsCompleted);
            Assert.Null(_service.JobInfo.GenerationId);
            Assert.False(controller.Response.Headers.ContainsKey("X-ApiCatalog-Generation"));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.IsType<OkResult>(await refresh);
        Assert.Equal(job.GenerationId, _service.JobInfo.GenerationId);
        Assert.Equal(job.GenerationId, controller.Response.Headers["X-ApiCatalog-Generation"].ToString());

        var downloads = _storage.Requests.Count;
        Assert.IsType<OkResult>(await CreateController().Post("job.json", job.GenerationId));
        Assert.Equal(downloads, _storage.Requests.Count);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("catalog-hash")]
    [InlineData("suffix-hash")]
    [InlineData("catalog-load")]
    [InlineData("suffix-load")]
    [InlineData("metadata")]
    [InlineData("generation")]
    public async Task FailedReload_IsNotAcknowledgedAndRetainsActiveGeneration(string failure)
    {
        var active = PublishGeneration();
        await _service.InvalidateCatalogAsync(active.GenerationId, CancellationToken.None);
        var activeCatalog = _service.Catalog;
        var catalog = failure == "catalog-load" ? "invalid catalog"u8.ToArray() : _catalog;
        var suffix = failure == "suffix-load" ? "invalid suffix"u8.ToArray() : _suffixTree;
        var requested = PublishGeneration(catalog, suffix);
        switch (failure)
        {
            case "unavailable":
                _storage.Blobs.TryRemove("catalog/apicatalog.dat", out _);
                break;
            case "catalog-hash":
                _storage.Blobs["catalog/apicatalog.dat"] = "different catalog"u8.ToArray();
                break;
            case "suffix-hash":
                _storage.Blobs["catalog/suffixtree.dat.deflate"] = "different suffix"u8.ToArray();
                break;
            case "metadata":
                _storage.Blobs[$"catalog/generations/{requested.GenerationId}/job.json"] = "null"u8.ToArray();
                break;
            case "generation":
                _storage.Blobs[$"catalog/generations/{requested.GenerationId}/job.json"] = JsonSerializer.SerializeToUtf8Bytes(active);
                break;
        }

        var controller = CreateController();
        var result = Assert.IsType<StatusCodeResult>(await controller.Post("job.json", requested.GenerationId));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        Assert.Equal(active.GenerationId, _service.JobInfo.GenerationId);
        Assert.Same(activeCatalog, _service.Catalog);
        Assert.False(controller.Response.Headers.ContainsKey("X-ApiCatalog-Generation"));
        Assert.Empty(Directory.GetFiles(_directory.FullName, "*.tmp"));

        var recovered = PublishGeneration();
        Assert.IsType<OkResult>(await CreateController().Post("job.json", recovered.GenerationId));
        Assert.Equal(recovered.GenerationId, _service.JobInfo.GenerationId);
    }

    [Fact]
    public async Task ConcurrentDuplicateNotifications_ShareOneActivation()
    {
        var job = PublishGeneration();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.BeforeRequest = async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("apicatalog.dat"))
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var first = CreateController().Post("job.json", job.GenerationId);
        Task<IActionResult> second;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            second = CreateController().Post("job.json", job.GenerationId);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        var results = await Task.WhenAll(first, second);

        Assert.All(results, result => Assert.IsType<OkResult>(result));
        Assert.Equal(1, _storage.Requests.Count(r => r == "GET catalog/apicatalog.dat"));
    }

    [Fact]
    public async Task OlderGeneration_DoesNotReplaceNewerActiveGeneration()
    {
        var older = PublishGeneration();
        var newer = PublishGeneration();
        await _service.InvalidateCatalogAsync(newer.GenerationId, CancellationToken.None);

        var result = Assert.IsType<StatusCodeResult>(await CreateController().Post("job.json", older.GenerationId));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        Assert.Equal(newer.GenerationId, _service.JobInfo.GenerationId);
    }

    [Fact]
    public async Task Startup_RejectsMixedGenerationArtifacts()
    {
        PublishGeneration();
        _storage.Blobs["catalog/apicatalog.dat"] = "different catalog"u8.ToArray();

        await Assert.ThrowsAsync<InvalidDataException>(() => _service.InvalidateAsync());

        Assert.Null(_service.JobInfo.GenerationId);
    }

    [Fact]
    public async Task LegacyMetadata_CanWarmUpButCannotAcknowledgeAnUnverifiableRefresh()
    {
        PublishGeneration();
        _storage.Blobs["catalog/job.json"] = JsonSerializer.SerializeToUtf8Bytes(
            new CatalogJobInfo(DateTimeOffset.UtcNow, true, ""));
        await _service.InvalidateAsync();
        var catalog = _service.Catalog;

        var controller = CreateController();
        var result = Assert.IsType<StatusCodeResult>(await controller.Post("job.json"));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        Assert.Same(catalog, _service.Catalog);
        Assert.False(controller.Response.Headers.ContainsKey("X-ApiCatalog-Generation"));
    }

    [Theory]
    [InlineData("designNotes.dat")]
    [InlineData("usageData.dat")]
    public async Task AuxiliaryReloadFailure_IsAwaitedAndRejected(string subject)
    {
        var result = Assert.IsType<StatusCodeResult>(await CreateController().Post(subject));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
    }

    [Theory]
    [InlineData("unknown", null)]
    [InlineData("job.json", "../../invalid")]
    public async Task InvalidNotification_IsRejected(string subject, string? generationId)
    {
        Assert.IsType<BadRequestResult>(await CreateController().Post(subject, generationId));
        Assert.Empty(_storage.Requests);
    }

    [Fact]
    public async Task Publisher_UploadsCompletionBeforeNotifyingAndPropagatesNotificationFailure()
    {
        var catalogPath = Path.Combine(_directory.FullName, "publish-catalog.dat");
        var suffixPath = Path.Combine(_directory.FullName, "publish-suffix.dat");
        await File.WriteAllBytesAsync(catalogPath, _catalog);
        using (var suffix = File.Create(suffixPath))
            new SuffixTreeBuilder().WriteSuffixTree(suffix);
        string? publishedGeneration = null;
        var webhook = new TestWebhook(async generationId =>
        {
            publishedGeneration = generationId;
            var manifest = _storage.Blobs[$"catalog/generations/{generationId}/job.json"];
            Assert.Equal(manifest, _storage.Blobs["catalog/job.json"]);
            var job = JsonSerializer.Deserialize<CatalogJobInfo>(manifest)!;
            Assert.True(job.Success);
            Assert.Equal(generationId, job.GenerationId);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(_storage.Blobs["catalog/apicatalog.dat"])), job.CatalogSha256);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(_storage.Blobs["catalog/suffixtree.dat.deflate"])), job.SuffixTreeSha256);
            Assert.IsType<OkResult>(await CreateController().Post("job.json", generationId));
            throw new HttpRequestException("Acknowledgment lost.");
        });
        var main = CreateGenerator(webhook);

        await Assert.ThrowsAsync<HttpRequestException>(() => main.PublishAsync(catalogPath, suffixPath));

        Assert.NotNull(publishedGeneration);
        Assert.Equal(publishedGeneration, _service.JobInfo.GenerationId);
        Assert.True(JsonSerializer.Deserialize<CatalogJobInfo>(_storage.Blobs["catalog/job.json"])!.Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionUploadFailure_DoesNotNotify(bool failLatestPointer)
    {
        var previous = PublishGeneration();
        var catalogPath = Path.Combine(_directory.FullName, "publish-catalog.dat");
        var suffixPath = Path.Combine(_directory.FullName, "publish-suffix.dat");
        await File.WriteAllBytesAsync(catalogPath, _catalog);
        using (var suffix = File.Create(suffixPath))
            new SuffixTreeBuilder().WriteSuffixTree(suffix);
        var notified = false;
        var main = CreateGenerator(new TestWebhook(_ =>
        {
            notified = true;
            return Task.CompletedTask;
        }));
        _storage.BeforeRequest = request =>
        {
            if (request.Method == HttpMethod.Put &&
                (failLatestPointer
                    ? request.RequestUri!.AbsolutePath == "/catalog/job.json"
                    : request.RequestUri!.AbsolutePath.Contains("/generations/")))
            {
                throw new Azure.RequestFailedException(503, "Completion metadata upload failed.");
            }
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<Azure.RequestFailedException>(() => main.PublishAsync(catalogPath, suffixPath));

        Assert.False(notified);
        Assert.Equal(previous.GenerationId, JsonSerializer.Deserialize<CatalogJobInfo>(_storage.Blobs["catalog/job.json"])!.GenerationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRun_DoesNotOverwriteCompletionOrHideOriginalError(bool failFailureRecord)
    {
        var previous = PublishGeneration();
        var main = CreateGenerator(new TestWebhook(_ => throw new InvalidOperationException("Must not notify.")));
        if (failFailureRecord)
        {
            _storage.BeforeRequest = request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("last-attempt.json"))
                    throw new InvalidOperationException("Failure record upload failed.");
                return Task.CompletedTask;
            };
        }

        var error = await Assert.ThrowsAsync<Azure.RequestFailedException>(() => main.RunAsync(Array.Empty<string>(), CancellationToken.None));

        Assert.Equal(404, error.Status);
        Assert.Equal(previous.GenerationId, JsonSerializer.Deserialize<CatalogJobInfo>(_storage.Blobs["catalog/job.json"])!.GenerationId);
        if (!failFailureRecord)
            Assert.False(JsonSerializer.Deserialize<CatalogJobInfo>(_storage.Blobs["catalog/last-attempt.json"])!.Success);
    }

    private GenCatalog.Main CreateGenerator(ApisOfDotNetWebHook webhook)
    {
        var actions = new GitHubActionsEnvironment();
        var store = new ApisOfDotNetStore(new RefreshTestEnvironment(),
            Options.Create(new ApisOfDotNetStoreOptions { AzureStorageServiceUrl = "https://storage.invalid" }),
            NullLogger<ApisOfDotNetStore>.Instance, _storage.CreateClient());
        return new GenCatalog.Main(new ApisOfDotNetPathProvider(), store, webhook, actions,
            new GitHubActionsSummaryTable(new GitHubActionsLog(actions)));
    }

    private CatalogJobInfo PublishGeneration(byte[]? catalog = null, byte[]? suffix = null)
    {
        catalog ??= _catalog;
        suffix ??= _suffixTree;
        var job = new CatalogJobInfo(DateTimeOffset.UtcNow.AddMinutes(++_generationNumber), true, "") {
            GenerationId = Guid.NewGuid().ToString("N"),
            CatalogSha256 = Convert.ToHexString(SHA256.HashData(catalog)),
            SuffixTreeSha256 = Convert.ToHexString(SHA256.HashData(suffix))
        };
        _storage.Blobs["catalog/apicatalog.dat"] = catalog;
        _storage.Blobs["catalog/suffixtree.dat.deflate"] = suffix;
        _storage.Blobs["catalog/job.json"] = JsonSerializer.SerializeToUtf8Bytes(job);
        _storage.Blobs[$"catalog/generations/{job.GenerationId}/job.json"] = JsonSerializer.SerializeToUtf8Bytes(job);
        return job;
    }

    private WebHookController CreateController()
    {
        return new WebHookController(
            Options.Create(new ApisOfDotNetOptions {
                AzureStorageServiceUrl = "https://storage.invalid",
                ApisOfDotNetWebHookSecret = "secret"
            }),
            _service,
            NullLogger<WebHookController>.Instance) {
            ControllerContext = new ControllerContext {
                HttpContext = new DefaultHttpContext {
                    Request = { Body = new MemoryStream(Encoding.UTF8.GetBytes("secret")) }
                }
            }
        };
    }

    public void Dispose()
    {
        _storage.Dispose();
        _directory.Delete(recursive: true);
    }

    private sealed class TestWebhook(Func<string, Task> invoke) : ApisOfDotNetWebHook
    {
        public override Task InvokeAsync(ApisOfDotNetWebHookSubject subject)
            => throw new InvalidOperationException("The publisher must identify the generation.");

        public override Task InvokeAsync(ApisOfDotNetWebHookSubject subject, string generationId)
            => invoke(generationId);
    }
}
