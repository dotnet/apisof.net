using System.IO.Compression;
using System.Security.Cryptography;
using ApisOfDotNet.Shared;
using Azure.Storage.Blobs;
using Terrajobst.ApiCatalog;
using Terrajobst.ApiCatalog.DesignNotes;
using Terrajobst.ApiCatalog.Features;

namespace ApisOfDotNet.Services;

public sealed class CatalogService
{
    private readonly BlobStorageService _blobStorageService;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<CatalogService> _logger;
    private readonly string _cacheDirectory;
    private readonly SemaphoreSlim _reloadGate = new(1, 1);

    private readonly BlobSource<ApiCatalogModel> _catalogBlobSource;
    private readonly BlobSource<SuffixTree> _suffixTreeBlobSource;
    private readonly BlobSource<CatalogJobInfo> _catalogJobBlobSource;
    private readonly BlobSource<DesignNoteDatabase> _designNotesBlobSource;
    private readonly BlobSource<FeatureUsageData> _usageBlobSource;
    private volatile CatalogData _data = CatalogData.Empty;

    public CatalogService(BlobStorageService blobStorageService,
                          IWebHostEnvironment environment,
                          ILogger<CatalogService> logger)
        : this(blobStorageService, environment, logger,
               Environment.GetEnvironmentVariable("APISOFDOTNET_INDEX_PATH") ??
               Path.GetDirectoryName(typeof(CatalogService).Assembly.Location)!)
    {
    }

    internal CatalogService(BlobStorageService blobStorageService,
                            IWebHostEnvironment environment,
                            ILogger<CatalogService> logger,
                            string cacheDirectory)
    {
        ThrowIfNull(blobStorageService);
        ThrowIfNull(environment);
        ThrowIfNull(logger);

        _blobStorageService = blobStorageService;
        _environment = environment;
        _logger = logger;
        _cacheDirectory = cacheDirectory;

        _catalogBlobSource = CreateBlobSource("catalog", "apicatalog.dat", ApiCatalogModel.LoadAsync);
        _suffixTreeBlobSource = CreateBlobSource("catalog", "suffixtree.dat.deflate", SuffixTree.LoadDeflate);
        _catalogJobBlobSource = CreateBlobSource("catalog", "job.json", CatalogJobInfo.Load);
        _designNotesBlobSource = CreateBlobSource("catalog", "designNotes.dat", DesignNoteDatabase.Load);
        _usageBlobSource = CreateBlobSource("usage", "usageData.dat", FeatureUsageData.Load);
    }

    public async Task InvalidateAsync()
    {
        await ReloadAsync(async () =>
        {
            var invalidateCachedDownload = !_environment.IsDevelopment();
            var jobInfo = await _catalogJobBlobSource.DownloadAsync(invalidateCachedDownload);
            ValidateGeneration(jobInfo, expectedGenerationId: null, allowLegacy: true);
            var catalogTask = _catalogBlobSource.DownloadAsync(invalidateCachedDownload, jobInfo.CatalogSha256);
            var suffixTreeTask = _suffixTreeBlobSource.DownloadAsync(invalidateCachedDownload, jobInfo.SuffixTreeSha256);
            var usageDataTask = DownloadWithFallbackAsync(_usageBlobSource, FeatureUsageData.Empty, invalidateCachedDownload);
            var designNotesTask = DownloadWithFallbackAsync(_designNotesBlobSource, DesignNoteDatabase.Empty, invalidateCachedDownload);
            await Task.WhenAll(catalogTask, suffixTreeTask, usageDataTask, designNotesTask);
            _data = new CatalogData(catalogTask.Result, suffixTreeTask.Result, jobInfo, usageDataTask.Result, designNotesTask.Result);
        }, CancellationToken.None);
    }

    private async Task<T> DownloadWithFallbackAsync<T>(BlobSource<T> source, T fallback, bool invalidateCachedDownload)
    {
        try
        {
            return await source.DownloadAsync(invalidateCachedDownload);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load {BlobName}. Using empty fallback.", source.BlobName);
            return fallback;
        }
    }

    public Task InvalidateCatalog()
    {
        return InvalidateCatalogAsync(null, CancellationToken.None);
    }

    public Task InvalidateDesignNotes()
    {
        return ReloadAsync(ReloadDesignNotesAsync, CancellationToken.None);
    }

    public Task InvalidateUsageData()
    {
        return ReloadAsync(ReloadUsageDataAsync, CancellationToken.None);
    }

    private BlobSource<T> CreateBlobSource<T>(string containerName, string blobName, Func<string, T> loader)
    {
        return CreateBlobSource(containerName, blobName, s => Task.FromResult(loader(s)));
    }

    private BlobSource<T> CreateBlobSource<T>(string containerName, string blobName, Func<string, Task<T>> loader)
    {
        return new BlobSource<T>(_logger, _blobStorageService, containerName, blobName, _cacheDirectory, loader);
    }

    public ApiCatalogModel Catalog => _data.Catalog;

    public FeatureUsageData UsageData => _data.UsageData;

    public ApiCatalogStatistics CatalogStatistics => _data.Statistics;

    public CatalogJobInfo JobInfo => _data.JobInfo;

    public DesignNoteDatabase DesignNoteDatabase => _data.DesignNotes;

    public IEnumerable<ApiModel> Search(string query)
    {
        // TODO: Ideally, we'd limit the search results from inside, rather than ToArray()-ing and then limiting.
        // TODO: We should include positions.
        var data = _data;
        return data.SuffixTree.Lookup(query)
            .ToArray()
            .Select(t => data.Catalog.GetApiById(t.Value))
            .Distinct()
            .Take(200);
    }

    private abstract class BlobSource
    {
        protected BlobSource(string containerName,
                             string blobName,
                             string cacheDirectory)
        {
            ThrowIfNullOrEmpty(containerName);
            ThrowIfNullOrEmpty(blobName);

            ContainerName = containerName;
            BlobName = blobName;
            CacheDirectory = cacheDirectory;
        }

        public string ContainerName { get; }

        public string BlobName { get; }
        private string CacheDirectory { get; }

        protected string GetLocalPath()
        {
            return Path.Combine(CacheDirectory, Path.GetFileName(BlobName));
        }
    }

    private sealed class BlobSource<T> : BlobSource
    {
        private readonly ILogger<CatalogService> _logger;
        private readonly BlobStorageService _blobStorageService;
        private readonly Func<string, Task<T>> _loader;

        public BlobSource(ILogger<CatalogService> logger,
                          BlobStorageService blobStorageService,
                          string containerName,
                          string blobName,
                          string cacheDirectory,
                          Func<string, Task<T>> loader)
            : base(containerName, blobName, cacheDirectory)
        {
            ThrowIfNull(logger);
            ThrowIfNull(blobStorageService);
            ThrowIfNull(loader);

            _logger = logger;
            _blobStorageService = blobStorageService;
            _loader = loader;
        }

        public async Task<T> DownloadAsync(bool invalidateCachedDownload,
                                           string? expectedSha256 = null,
                                           CancellationToken cancellationToken = default)
        {
            var localPath = GetLocalPath();
            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            var download = invalidateCachedDownload || !File.Exists(localPath);
            var loadPath = download ? localPath + "." + Guid.NewGuid().ToString("N") + ".tmp" : localPath;
            try
            {
                if (download)
                {
                    _logger.LogInformation("Downloading {BlobName}...", BlobName);
                    var blobClient = _blobStorageService.GetBlobClient(ContainerName, BlobName);
                    await blobClient.DownloadToAsync(loadPath, cancellationToken);
                }

                if (expectedSha256 is not null)
                {
                    await using var stream = File.OpenRead(loadPath);
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
                    if (!string.Equals(hash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"{BlobName} does not match the requested generation.");
                }

                var result = await Task.Run(() => _loader(loadPath), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (download)
                    File.Move(loadPath, localPath, overwrite: true);

                _logger.LogInformation("Loaded {BlobName}.", BlobName);
                return result;
            }
            finally
            {
                if (download && File.Exists(loadPath))
                    File.Delete(loadPath);
            }
        }
    }

    private sealed class CatalogData
    {
        public static CatalogData Empty { get; } = new();

        private CatalogData()
            : this(ApiCatalogModel.Empty, SuffixTree.Empty, CatalogJobInfo.Empty, FeatureUsageData.Empty, DesignNoteDatabase.Empty)
        {
        }

        public CatalogData(ApiCatalogModel catalog, SuffixTree suffixTree, CatalogJobInfo jobInfo, FeatureUsageData usageData, DesignNoteDatabase designNotes)
        {
            ThrowIfNull(catalog);
            ThrowIfNull(suffixTree);
            ThrowIfNull(jobInfo);
            ThrowIfNull(usageData);
            ThrowIfNull(designNotes);

            Catalog = catalog;
            SuffixTree = suffixTree;
            JobInfo = jobInfo;
            UsageData = usageData;
            DesignNotes = designNotes;
            Statistics = catalog.GetStatistics();
        }

        public ApiCatalogModel Catalog { get; }

        public SuffixTree SuffixTree { get; }

        public CatalogJobInfo JobInfo { get; }

        public FeatureUsageData UsageData { get; }

        public DesignNoteDatabase DesignNotes { get; }

        public ApiCatalogStatistics Statistics { get; }

        public CatalogData WithCatalog(ApiCatalogModel catalog, SuffixTree suffixTree, CatalogJobInfo jobInfo)
        {
            ThrowIfNull(catalog);
            ThrowIfNull(suffixTree);
            ThrowIfNull(jobInfo);

            if (ReferenceEquals(catalog, Catalog) &&
                ReferenceEquals(suffixTree, SuffixTree) &&
                ReferenceEquals(jobInfo, JobInfo))
                return this;

            return new CatalogData(catalog, suffixTree, jobInfo, UsageData, DesignNotes);
        }

        public CatalogData WithUsageData(FeatureUsageData usageData)
        {
            ThrowIfNull(usageData);

            if (ReferenceEquals(usageData, UsageData))
                return this;

            return new CatalogData(Catalog, SuffixTree, JobInfo, usageData, DesignNotes);
        }

        public CatalogData WithDesignNotes(DesignNoteDatabase designNotes)
        {
            ThrowIfNull(designNotes);

            if (ReferenceEquals(designNotes, DesignNotes))
                return this;

            return new CatalogData(Catalog, SuffixTree, JobInfo, UsageData, designNotes);
        }
    }

    internal async Task<CatalogJobInfo> InvalidateCatalogAsync(string? generationId, CancellationToken cancellationToken)
    {
        CatalogJobInfo? activatedJob = null;
        await ReloadAsync(async () =>
        {
            if (generationId is not null && _data.JobInfo.GenerationId == generationId)
            {
                activatedJob = _data.JobInfo;
                return;
            }

            var source = generationId is null
                ? _catalogJobBlobSource
                : CreateBlobSource("catalog", $"generations/{generationId}/job.json", CatalogJobInfo.Load);
            var jobInfo = await source.DownloadAsync(true, cancellationToken: cancellationToken);
            ValidateGeneration(jobInfo, generationId);
            if (jobInfo.GenerationId != _data.JobInfo.GenerationId && jobInfo.Date < _data.JobInfo.Date)
                throw new InvalidDataException("Refusing to activate an older catalog generation.");

            var catalog = await _catalogBlobSource.DownloadAsync(true, jobInfo.CatalogSha256, cancellationToken);
            var suffixTree = await _suffixTreeBlobSource.DownloadAsync(true, jobInfo.SuffixTreeSha256, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _data = _data.WithCatalog(catalog, suffixTree, jobInfo);
            activatedJob = jobInfo;
            _logger.LogInformation("Activated catalog generation {GenerationId}.", jobInfo.GenerationId);
        }, cancellationToken);
        return activatedJob!;
    }

    private void ValidateGeneration(CatalogJobInfo jobInfo, string? expectedGenerationId, bool allowLegacy = false)
    {
        if (expectedGenerationId is not null && jobInfo.GenerationId != expectedGenerationId)
            throw new InvalidDataException("Completion metadata identifies a different catalog generation.");

        if (allowLegacy && jobInfo.GenerationId is null && expectedGenerationId is null)
        {
            _logger.LogWarning("Loading legacy catalog metadata without a verifiable generation ID.");
            return;
        }

        if (!jobInfo.Success ||
            !Guid.TryParseExact(jobInfo.GenerationId, "N", out _) ||
            !IsSha256(jobInfo.CatalogSha256) ||
            !IsSha256(jobInfo.SuffixTreeSha256))
        {
            throw new InvalidDataException("Catalog generation completion metadata is incomplete or unsuccessful.");
        }
    }

    private static bool IsSha256(string? value)
    {
        return value is { Length: 64 } && value.All(Uri.IsHexDigit);
    }

    private async Task ReloadAsync(Func<Task> reload, CancellationToken cancellationToken)
    {
        await _reloadGate.WaitAsync(cancellationToken);
        try
        {
            await reload();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reload catalog data. The previous active snapshot is retained.");
            throw;
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    private async Task ReloadDesignNotesAsync()
    {
        _logger.LogInformation("Reloading design notes...");

        const bool invalidateCachedDownload = true;
        var designNotes = await _designNotesBlobSource.DownloadAsync(invalidateCachedDownload);
        _data = _data.WithDesignNotes(designNotes);
    }

    private async Task ReloadUsageDataAsync()
    {
        _logger.LogInformation("Reloading usage data...");

        const bool invalidateCachedDownload = true;
        var usageData = await _usageBlobSource.DownloadAsync(invalidateCachedDownload);
        _data = _data.WithUsageData(usageData);
    }
}