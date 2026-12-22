using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.MergerFin.Configuration;

/// <summary>
/// Persistent configuration for the MergerFin plugin (Full API Key mode).
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Configured remote Jellyfin servers to federate via API Key.
    /// </summary>
    public List<RemoteServerConfig> Servers { get; set; } = [];

    /// <summary>
    /// Optional directory where .strm files are generated for remote-only movies and episodes.
    /// Leave empty to only inject remote versions onto existing local items without creating .strm files.
    /// </summary>
    public string StrmOutputPath { get; set; } = string.Empty;

    /// <summary>
    /// Local loopback base URL used inside generated .strm files and MediaSourceInfo paths.
    /// Defaults to http://127.0.0.1:8096.
    /// </summary>
    public string LocalBaseUrl { get; set; } = "http://127.0.0.1:8096";

    /// <summary>
    /// Propagate local playback progress, played state, and favorites back to remote servers
    /// by automatically matching remote users by username via API Key.
    /// </summary>
    public bool SyncWatchStateToUpstreams { get; set; } = true;

    /// <summary>
    /// Inject remote MediaSources onto matching local movies and episodes via IMediaSourceProvider.
    /// </summary>
    public bool EnableMultiVersionInjection { get; set; } = true;

    /// <summary>
    /// When true, do not create .strm files for movies/episodes already present locally (they are injected as extra versions instead).
    /// Set to false if you use a dedicated separate library (e.g. "Films SYNC") and want all remote items listed there.
    /// </summary>
    public bool SkipLocalDuplicatesInStrm { get; set; } = true;

    /// <summary>
    /// Automatically tag local movies and series with the display name(s) of the remote server(s) providing them.
    /// </summary>
    public bool TagItemsWithServerName { get; set; } = true;

    /// <summary>
    /// Display the source server banner visibly on Movie and Series detail pages via Taglines[0]
    /// (since jellyfin-web hides Jellyfin Tags on item detail pages).
    /// </summary>
    public bool ShowServerInTagline { get; set; } = true;

    /// <summary>
    /// Optional prefix prepended to server origin tags (e.g. "Source : " -> "Source : BelkaFlix").
    /// Leave empty to use the server display name directly.
    /// </summary>
    public string ServerTagPrefix { get; set; } = "Source : ";

    /// <summary>
    /// Optional tag added to movies and series that also exist as real local files (non-.strm),
    /// e.g. "Local" or your own server name. Leave empty to only tag remote server sources.
    /// </summary>
    public string LocalServerTag { get; set; } = string.Empty;

    /// <summary>
    /// How long (in hours) an item that disappeared from a remote server is kept (index + .strm)
    /// before being removed. Protects against transient glitches on the remote side. 0 = remove immediately.
    /// </summary>
    public int RemovalGraceHours { get; set; } = 2;

    /// <summary>
    /// If a remote server suddenly loses more than this percentage of its items in one sync, the drop is
    /// treated as suspicious: previous items are kept until the drop is confirmed by
    /// <see cref="MassRemovalConfirmSyncs"/> consecutive syncs. 0 = disabled.
    /// </summary>
    public int MassRemovalGuardPercent { get; set; } = 30;

    /// <summary>
    /// Number of consecutive syncs that must confirm a mass removal before it is applied.
    /// </summary>
    public int MassRemovalConfirmSyncs { get; set; } = 3;

    /// <summary>
    /// Scheduled runs are incremental (only items added/changed on the remote since the last run).
    /// A full re-index of every server, which also detects removals, runs at most every N hours.
    /// </summary>
    public int FullSyncIntervalHours { get; set; } = 6;

    /// <summary>
    /// Tell the other MergerFin servers right away when a movie/episode is added, re-identified or removed here,
    /// so they fetch just that change instead of waiting for their next sync.
    /// </summary>
    public bool AnnounceChangesToPeers { get; set; } = true;

    /// <summary>
    /// For remote movies the remote server never identified (no TMDb/IMDb id), look the title up on TMDb
    /// so the movie gets proper metadata, poster and deduplication.
    /// </summary>
    public bool AutoIdentifyMovies { get; set; } = true;

    /// <summary>
    /// For remote movies still unidentified, reuse the remote server's poster (poster.jpg next to the .strm).
    /// </summary>
    public bool UseRemotePosterFallback { get; set; } = true;

    /// <summary>
    /// Episodes for which Jellyfin found no image: reuse the remote server's (thumb.jpg next to the .strm).
    /// </summary>
    public bool UseRemoteEpisodeImages { get; set; } = true;

    /// <summary>
    /// Add <see cref="StrmOutputPath"/> to the Intro Skipper plugin's excluded paths, when it is installed:
    /// it cannot analyse .strm files and retries them on every run. Remote titles get their segments from the
    /// remote server instead (MergerFin media segment provider).
    /// </summary>
    public bool ExcludeFromIntroSkipper { get; set; } = true;

    /// <summary>
    /// Manual identifications for remote movies the automatic search gets wrong or cannot find.
    /// </summary>
    public List<TitleOverrideConfig> TitleOverrides { get; set; } = [];

    /// <summary>
    /// Where the source server is shown on Movie/Series pages:
    /// "auto" (link button on web-based apps, first line of the synopsis on the native apps listed in
    /// <see cref="OverviewClients"/>), "chip" (link button next to IMDb / TMDB), "tagline" (above the synopsis),
    /// "both" (chip + tagline) or "none".
    /// </summary>
    public string ServerBadgeMode { get; set; } = "auto";

    /// <summary>
    /// Native apps (matched on the client name, case-insensitive, comma separated) that do not show the
    /// link buttons: in "auto" mode they get "Source : Alix" as the first line of the synopsis instead.
    /// Any other client (web-based apps, request apps, scripts) keeps the synopsis untouched.
    /// </summary>
    public string OverviewClients { get; set; } =
        "Swiftfin, Streamyfin, Fladder, Findroid, Android TV, Infuse, Kodi, JellyCon, Roku, Wholphin, Moonfin, SenPlayer, VidHub, Yamby, OptiFin";

    /// <summary>
    /// Jellyfin plugin repository manifest checked for MergerFin updates.
    /// </summary>
    public string UpdateManifestUrl { get; set; } = "https://raw.githubusercontent.com/AL1X0/mergerfin/main/manifest.json";
}

public class TitleOverrideConfig
{
    /// <summary>Remote title key as listed in "To identify" (e.g. "Twisters.mkv (2024)").</summary>
    public string Match { get; set; } = string.Empty;

    /// <summary>TMDb movie id. Empty with <see cref="Skip"/> = leave unidentified.</summary>
    public string TmdbId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public int? Year { get; set; }

    public bool Skip { get; set; }
}

public class RemoteServerConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Jellyfin API Key created in Dashboard -> API Keys on the remote server.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Legacy fallback for existing XML configs migrated from v0.1.0-v0.1.3.
    /// </summary>
    public string AccessToken { get; set; } = string.Empty;

    public int Priority { get; set; } = 100;

    /// <summary>
    /// "proxy" (stream bytes through local Jellyfin) or "redirect" (HTTP 302 to remote server).
    /// </summary>
    public string StreamMode { get; set; } = "proxy";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Optional public address of this server, used for the "Source" link on item pages
    /// when <see cref="BaseUrl"/> is an internal address. Empty = use BaseUrl.
    /// </summary>
    public string PublicUrl { get; set; } = string.Empty;

    /// <summary>
    /// Optional per-library routing overrides for this remote server.
    /// Libraries not listed (or set to "auto") are automatically routed by name and type
    /// (e.g. libraries containing anime/animé/japanim go to "Anime", movies to "Movies", shows to "Shows").
    /// </summary>
    public List<LibraryMappingConfig> LibraryMappings { get; set; } = [];

    public string GetEffectiveApiKey()
    {
        return !string.IsNullOrWhiteSpace(ApiKey) ? ApiKey.Trim() : (AccessToken ?? string.Empty).Trim();
    }
}

public class LibraryMappingConfig
{
    /// <summary>
    /// Remote Jellyfin library ItemId (from GET /Library/VirtualFolders).
    /// </summary>
    public string RemoteLibraryId { get; set; } = string.Empty;

    /// <summary>
    /// Cached remote library name (used for UI display and fallback matching).
    /// </summary>
    public string RemoteLibraryName { get; set; } = string.Empty;

    /// <summary>
    /// Target subfolder under StrmOutputPath:
    /// "" or "auto" = automatic detection, "Movies", "Shows", "Anime", any custom folder name,
    /// or "ignore" = skip this remote library completely.
    /// </summary>
    public string TargetFolder { get; set; } = string.Empty;
}
