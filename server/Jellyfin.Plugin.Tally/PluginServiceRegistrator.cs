using System;
using System.Linq;
using System.Net.Http;
using Jellyfin.Plugin.Tally.Client;
using Jellyfin.Plugin.Tally.Scores;
using Jellyfin.Plugin.Tally.Services;
using Jellyfin.Plugin.Tally.Sources;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Tally;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddDataProtection();
        // HttpClientFactory logs full request paths, which an Xtream provider uses for the account and password.
        services.AddHttpClient("jellytv")
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                // Sites often gate pages behind a Set-Cookie + redirect dance —
                // without a jar the request loops until redirect-limit errors.
                UseCookies = true,
                CookieContainer = new System.Net.CookieContainer(),
                // logos and pages named by sources: never the cloud metadata service (see NetworkGuard)
                ConnectCallback = NetworkGuard.ConnectCallback((_, address, _) => !NetworkGuard.IsForbidden(address))
            })
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(30));

        services.AddHttpClient("jellytv-proxy")
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                // what upstream playlists name is fetched for viewers: never the server's own network, unless a
                // source is there (NetworkGuard)
                ConnectCallback = NetworkGuard.ConnectCallback(sp.GetRequiredService<UpstreamGuard>().Allows),
                // Raw pass-through: no Accept-Encoding advertised, so upstreams
                // never gzip — avoids decompression latency on multi-MB segments
                // and content-length mismatches.
                AllowAutoRedirect = true,
                // No shared cookie jar: a handler-owned CookieContainer would
                // merge upstream Set-Cookie across different channels' hosts
                // and duplicate any configured Cookie header.
                UseCookies = false
            })
            // Generous: the timeout CTS stays armed through body streaming —
            // a slow 6s segment must not be aborted mid-body.
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(120));

        // Jellyfin's own client (its M3U tuner reads Tally's playlist with it): the feed key goes along as a header on
        // loopback reads of Tally's playlist and guide, so the tuner's address, from which Jellyfin derives every
        // channel's Live TV id, stays keyless (see FeedKeyHandler, LiveTvRegistrationService)
        services.AddHttpClient(NamedClient.Default)
            .AddHttpMessageHandler(sp =>
            {
                var signer = sp.GetRequiredService<StreamSigner>();
                return new FeedKeyHandler(() => Api.LiveTvFeedController.FeedKey(signer));
            });

        // First-time download of the headless browser for web page sources (Playwright driver ~60 MB, Chromium ~120 MB):
        // no overall timeout, slow links just take longer; BrowserRuntime cancels after 30 minutes.
        services.AddHttpClient("jellytv-download")
            .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan);

        services.AddTransient<IStartupFilter, WebInjectionStartupFilter>();

        services.AddSingleton<StreamSigner>();
        services.AddSingleton<UpstreamGuard>();
        services.AddSingleton<BrowserRuntime>();
        services.AddSingleton<BrowserFetchService>();
        services.AddSingleton<UpstreamFetcher>();
        services.AddSingleton<ProxyCache>();
        services.AddSingleton<UserSettingsStore>();
        services.AddSingleton<SourceManager>();
        services.AddSingleton<Live.LiveLadderService>();
        services.AddSingleton<ScoreboardService>();
        services.AddSingleton<LeagueDetector>();
        services.AddSingleton<TeamDirectory>();
        services.AddSingleton<CardArtService>();
        services.AddSingleton<GameArtService>();
        services.AddSingleton<TvAppService>();

        // Client API: the board is assembled by enrichers — add a feature module by adding a line here.
        services.AddSingleton<EventFeed>();
        services.AddSingleton<LiveTvItemIndex>();
        services.AddSingleton<IBoardEnricher, ScoresEnricher>();
        services.AddSingleton<Dvr.DvrService>();
        services.AddSingleton<IBoardEnricher, Dvr.DvrEnricher>();
        services.AddHostedService(sp => sp.GetRequiredService<Dvr.DvrService>());
        services.AddHostedService(sp => sp.GetRequiredService<Live.LiveLadderService>());
        // the RedZone channel: one stream cutting between the live games' sessions
        services.AddSingleton<Live.RedZoneService>();
        services.AddHostedService(sp => sp.GetRequiredService<Live.RedZoneService>());
        services.AddHostedService<RefreshService>();
        // searches for games' streams around their start and on a viewer's find
        services.AddSingleton<StreamSearchService>();
        services.AddHostedService(sp => sp.GetRequiredService<StreamSearchService>());
        services.AddHostedService(sp => sp.GetRequiredService<LeagueDetector>());
        services.AddHostedService<LiveTvRegistrationService>();
        // Live TV: the real bitrate of Tally's channels, so clients under 20 Mbps get them remuxed, not transcoded.
        // A plugin's tuner hosts are asked before Jellyfin's own; this one fills in the media info of Tally's channels
        // and passes every other channel on (see TallyTunerHost).
        services.AddSingleton<LiveStreamFacts>();
        services.AddSingleton<ITunerHost>(sp => new TallyTunerHost(
            () => sp.GetService<ITunerHostManager>()?.TunerHosts
                .FirstOrDefault(h => h is not TallyTunerHost && string.Equals(h.Type, "m3u", StringComparison.OrdinalIgnoreCase)),
            () => sp.GetService<LiveStreamFacts>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<TallyTunerHost>>()));
        services.AddHostedService<LiveCardRefreshService>();
        services.AddHostedService<PluginRepositoryService>();

        // LG TVs: keeps Developer Mode on for the TVs Tally for LG installed Tally on
        services.AddSingleton(sp => new LgDevModeService(
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<LgDevModeService>>()));
        services.AddHostedService(sp => sp.GetRequiredService<LgDevModeService>());
    }
}
