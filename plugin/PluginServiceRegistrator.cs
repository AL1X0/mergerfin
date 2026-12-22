using Jellyfin.Plugin.MergerFin.Api;
using Jellyfin.Plugin.MergerFin.Providers;
using Jellyfin.Plugin.MergerFin.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.MergerFin;

/// <summary>
/// Registers MergerFin services, media source provider, PlaybackInfo filter, and watch-state sync into Jellyfin DI.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient("MergerFinStream").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            // Bytes go through untouched (a decompressed body would not match Content-Length / Content-Range).
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
        });
        serviceCollection.AddSingleton<UpstreamClient>();
        serviceCollection.AddSingleton<IntroSkipperBridge>();
        serviceCollection.AddSingleton<IMediaSegmentProvider, MergerFinSegmentProvider>();
        serviceCollection.AddSingleton<RemoteCatalogStore>();
        serviceCollection.AddSingleton<MovieIdentifier>();
        serviceCollection.AddSingleton<CatalogSyncService>();
        serviceCollection.AddSingleton<UpdateService>();
        serviceCollection.AddSingleton<RemoteSubtitleProxy>();
        serviceCollection.AddSingleton<PlaybackInfoFixFilter>();
        serviceCollection.AddSingleton<IMediaSourceProvider, MergerFinMediaSourceProvider>();
        serviceCollection.AddHostedService<WatchStateSyncService>();
        serviceCollection.AddHostedService<PeerAnnounceService>();
        serviceCollection.PostConfigure<MvcOptions>(options =>
        {
            options.Filters.AddService<PlaybackInfoFixFilter>();
        });
    }
}
