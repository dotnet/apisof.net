using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace ApisOfDotNet.Shared;

public sealed class PageErrorBoundary : ErrorBoundary
{
    [Inject]
    private IHttpContextAccessor HttpContextAccessor { get; set; } = default!;

    protected override Task OnErrorAsync(Exception exception)
    {
        if (!RendererInfo.IsInteractive &&
            HttpContextAccessor.HttpContext?.Response is { HasStarted: false } response)
        {
            response.StatusCode = StatusCodes.Status500InternalServerError;
        }

        return base.OnErrorAsync(exception);
    }
}
