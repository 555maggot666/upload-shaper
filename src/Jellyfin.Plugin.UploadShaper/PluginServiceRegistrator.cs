using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Filters;
using Jellyfin.Plugin.UploadShaper.Middleware;
using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.UploadShaper;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ReservationService>();
        serviceCollection.AddSingleton<PlaybackTracker>();
        serviceCollection.AddSingleton<IJellyfinLookup, JellyfinLookup>();
        serviceCollection.AddSingleton<IStatusLookup, StatusLookup>();
        serviceCollection.AddSingleton<StreamControl>();
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<PlaybackInfoLimitFilter>());
        serviceCollection.AddHostedService<ReservationSweepService>();

        // No factory loggers: they would write the measurement URL, which may contain credentials.
        serviceCollection.AddHttpClient(UploadMeasurementService.HttpClientName).RemoveAllLoggers();
        serviceCollection.AddSingleton<UploadMeter>();
        serviceCollection.AddHostedService<UploadMeasurementService>();

        serviceCollection.AddSingleton<DownloadMeter>();
        serviceCollection.AddSingleton<DownloadThrottle>();
        serviceCollection.AddSingleton<IStartupFilter, DownloadThrottleStartupFilter>();
    }
}
