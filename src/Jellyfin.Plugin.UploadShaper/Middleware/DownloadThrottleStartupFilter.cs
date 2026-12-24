using Jellyfin.Plugin.UploadShaper.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UploadShaper.Middleware;

/// <summary>
/// Puts a middleware in front of the whole Jellyfin pipeline that wraps the response body of download requests,
/// see <see cref="ThrottledResponseBody"/>. All other requests pass untouched.
/// The services are resolved per request, so that nothing here can stop the server from starting.
/// </summary>
public sealed class DownloadThrottleStartupFilter : IStartupFilter
{
    private readonly ILogger<DownloadThrottleStartupFilter> _logger;
    private readonly LogThrottle _logThrottle = new();

    public DownloadThrottleStartupFilter(ILogger<DownloadThrottleStartupFilter> logger)
    {
        _logger = logger;
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InvokeAsync);
        next(app);
    };

    private async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        // Only a cheap pre-selection; whether this really is a download is decided at the first write.
        if (!HttpMethods.IsGet(context.Request.Method)
            || context.Request.Path.Value?.TrimEnd('/').EndsWith("/Download", StringComparison.OrdinalIgnoreCase) != true
            || context.Features.Get<IHttpResponseBodyFeature>() is not { } inner)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var body = new ThrottledResponseBody(context, inner, LogFailure);
        context.Features.Set<IHttpResponseBodyFeature>(body);
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Features.Set(inner);
            body.Release();
        }
    }

    private void LogFailure(Exception ex)
    {
        try
        {
            if (_logThrottle.ShouldLog(ex.GetType().Name + ex.Message))
            {
                _logger.LogWarning(ex, "Upload Shaper: Could not limit a download, it continues unlimited.");
            }
        }
        catch (Exception)
        {
            // A broken log must not break a download.
        }
    }
}
