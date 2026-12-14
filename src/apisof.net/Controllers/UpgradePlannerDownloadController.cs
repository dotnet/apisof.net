using ApisOfDotNet.Services;
using Azure.Storage.Blobs.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace ApisOfDotNet.Controllers;

[ApiController]
[Route("/upgrade-planner/download")]
[AllowAnonymous]
public sealed class UpgradePlannerDownloadController : Controller
{
    private readonly BlobStorageService _blobStorageService;

    public UpgradePlannerDownloadController(BlobStorageService blobStorageService)
    {
        ThrowIfNull(blobStorageService);

        _blobStorageService = blobStorageService;
    }

    [HttpGet]
    [HttpHead]
    [Produces("application/octet-stream")]
    [ProducesResponseType(typeof(FileStreamResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status206PartialContent)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(StatusCodes.Status416RangeNotSatisfiable)]
    public async Task<FileStreamResult> Get(CancellationToken cancellationToken)
    {
        const string fileName = "NetUpgradePlanner-win-Setup.exe";
        var blobClient = _blobStorageService.GetBlobClient("squirrel", fileName);
        var properties = (await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken)).Value;
        var options = new BlobOpenReadOptions(allowModifications: false)
        {
            Conditions = new BlobRequestConditions { IfMatch = properties.ETag }
        };
        var stream = await blobClient.OpenReadAsync(options, cancellationToken);
        return new FileStreamResult(stream, "application/octet-stream")
        {
            FileDownloadName = fileName,
            EnableRangeProcessing = true,
            EntityTag = new EntityTagHeaderValue(properties.ETag.ToString()),
            LastModified = properties.LastModified
        };
    }
}
