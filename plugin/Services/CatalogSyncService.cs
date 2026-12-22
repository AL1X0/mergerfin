using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MergerFin.Configuration;
using Jellyfin.Plugin.MergerFin.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MergerFin.Services;

/// <summary>
/// Synchronizes catalogs from all enabled remote Jellyfin servers, updates RemoteCatalogStore,
/// and optionally writes .strm stubs for remote-only items not already present locally.
///
/// Three kinds of runs:
/// - full: re-index every item of a server (also detects removals); at most every FullSyncIntervalHours,
///   or when the server config changed, or on demand;
/// - incremental: only items added/re-saved on the remote since the last run (cheap, scheduled runs);
/// - local: no remote call, only re-apply the catalog to the local library (.strm, tags), e.g. right after a
///   local movie was added or deleted.
/// Peers running MergerFin announce their changes (POST /MergerFin/Peer/Announce), which queues an
/// incremental run for that server only.
/// </summary>
public class CatalogSyncService
{
    /// <summary>Incremental fetches look back this much before the previous run (clock skew between servers).</summary>
    private static readonly TimeSpan IncrementalOverlap = TimeSpan.FromHours(1);

    private readonly UpstreamClient _client;
    private readonly RemoteCatalogStore _store;
    private readonly ILibraryManager _libraryManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly MovieIdentifier _identifier;
    private readonly IntroSkipperBridge _introSkipper;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;

    /// <summary>Episodes whose remote image could not be used, and when to try again.</summary>
    private readonly Dictionary<Guid, DateTime> _episodeImageRetry = new();
    private readonly ILogger<CatalogSyncService> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly ConcurrentDictionary<string, int> _massRemovalStreak = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _queueLock = new();
    private SyncRequest? _pending;
    private bool _pumping;

    private volatile bool _isRunning;

    public CatalogSyncService(
        UpstreamClient client,
        RemoteCatalogStore store,
        ILibraryManager libraryManager,
        ILibraryMonitor libraryMonitor,
        MovieIdentifier identifier,
        IntroSkipperBridge introSkipper,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        ILogger<CatalogSyncService> logger)
    {
        _introSkipper = introSkipper;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _client = client;
        _store = store;
        _libraryManager = libraryManager;
        _libraryMonitor = libraryMonitor;
        _identifier = identifier;
        _logger = logger;
    }

    public bool IsRunning => _isRunning;

    /// <summary>
    /// Scheduled task / legacy entry point: incremental for every server, full where it is due.
    /// Skipped when a run is already in progress.
    /// </summary>
    public async Task SyncAllAsync(IProgress<double>? progress, CancellationToken ct)
    {
        if (!await _syncLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            _logger.LogInformation("MergerFin sync already in progress; skipping overlapping trigger.");
            return;
        }

        try
        {
            await RunLockedAsync(SyncRequest.Auto(), progress, ct).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>
    /// Queues a run (from the UI, a peer announcement or a local library change). Requests arriving while
    /// a run is in progress are merged and executed right after it.
    /// </summary>
    public void Enqueue(SyncRequest request)
    {
        lock (_queueLock)
        {
            _pending = _pending == null ? request : _pending.Merge(request);
            if (_pumping)
            {
                return;
            }

            _pumping = true;
        }

        _ = Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        try
        {
            // Let a burst of announcements / library events coalesce into one run.
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            while (true)
            {
                SyncRequest? request;
                lock (_queueLock)
                {
                    request = _pending;
                    _pending = null;
                    if (request == null)
                    {
                        _pumping = false;
                        return;
                    }
                }

                await _syncLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    await RunLockedAsync(request, null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "MergerFin queued sync failed");
                }
                finally
                {
                    _syncLock.Release();
                }
            }
        }
        catch (Exception ex)
        {
            lock (_queueLock)
            {
                _pumping = false;
            }

            _logger.LogError(ex, "MergerFin sync queue stopped");
        }
    }

    private async Task RunLockedAsync(SyncRequest request, IProgress<double>? progress, CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null)
        {
            return;
        }

        _isRunning = true;
        _introSkipper.Apply(cfg);
        var runStart = DateTime.UtcNow;
        try
        {
            var enabledServers = cfg.Servers
                .Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.BaseUrl) && !string.IsNullOrWhiteSpace(s.GetEffectiveApiKey()))
                .OrderBy(s => s.Priority)
                .ToList();

            var allSources = new List<IndexedRemoteSource>();
            var errors = new List<string>();
            var modes = new List<string>();

            // Last-known catalog, grouped by server: a server (or library) that fails this round keeps
            // its previous items instead of being wiped (which would delete every .strm and the
            // matching Jellyfin items, losing watch state and favorites).
            var previousByServer = _store.GetAllSources()
                .GroupBy(s => s.ServerId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < enabledServers.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var srv = enabledServers[i];
                var previous = previousByServer.TryGetValue(srv.Id, out var prev) ? prev : [];
                var state = _store.GetServerState(srv.Id);

                // Removals announced by the server itself are applied right away (no grace: the owner says it is gone).
                if (request.Removed.TryGetValue(srv.Id, out var removedIds) && removedIds.Count > 0)
                {
                    var before = previous.Count;
                    previous = previous.Where(p => !removedIds.Contains(p.RemoteItemId)).ToList();
                    if (previous.Count != before)
                    {
                        _logger.LogInformation("MergerFin: {Server} announced {Count} removed item(s)", srv.Name, before - previous.Count);
                    }
                }

                var mode = request.ModeFor(srv.Id, state, ServerFingerprint(srv), cfg.FullSyncIntervalHours);
                List<IndexedRemoteSource> serverSources;
                if (mode == SyncMode.None)
                {
                    serverSources = previous;
                }
                else
                {
                    var fetchStart = DateTime.UtcNow;
                    state.LastAttemptUtc = fetchStart;
                    try
                    {
                        if (string.IsNullOrWhiteSpace(state.RemoteSystemId))
                        {
                            state.RemoteSystemId = await _client.FetchSystemIdAsync(srv, ct).ConfigureAwait(false);
                        }

                        var seenItemIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var since = mode == SyncMode.Incremental ? state.LastFetchStartUtc - IncrementalOverlap : null;
                        var fetched = await SyncServerItemsAsync(srv, previous, errors, since, seenItemIds, ct).ConfigureAwait(false);

                        if (mode == SyncMode.Full)
                        {
                            serverSources = ApplyMassRemovalGuard(cfg, srv, previous, fetched, errors);
                            serverSources = ApplyRemovalGrace(cfg, previous, serverSources);
                            state.LastFullUtc = fetchStart;
                            state.ConfigFingerprint = ServerFingerprint(srv);
                        }
                        else
                        {
                            // Replace the sources of every item the remote re-sent; keep everything else.
                            serverSources = previous.Where(p => !seenItemIds.Contains(p.RemoteItemId)).Concat(fetched).ToList();
                        }

                        state.LastFetchStartUtc = fetchStart;
                        state.LastSuccessUtc = DateTime.UtcNow;
                        state.Online = true;
                        state.LastMode = mode == SyncMode.Full ? "full" : "incremental";
                        state.LastError = string.Empty;
                        modes.Add($"{srv.Name}:{state.LastMode}");
                        _logger.LogInformation(
                            "MergerFin {Mode} sync of {Server}: {Fetched} source(s) fetched, {Count} indexed",
                            state.LastMode, srv.Name, fetched.Count, serverSources.Count);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        serverSources = previous;
                        state.Online = false;
                        state.LastError = ex.Message;
                        _logger.LogWarning(ex, "MergerFin failed to sync server {Server}; keeping its {Count} last-known sources", srv.Name, previous.Count);
                        errors.Add($"{srv.Name}: {ex.Message} (kept {previous.Count} last-known items)");
                    }
                }

                foreach (var s in serverSources)
                {
                    // Keep display data in line with the current config (server renamed / re-prioritized).
                    s.ServerName = srv.Name;
                    s.ServerPriority = srv.Priority;
                }

                allSources.AddRange(serverSources);
                progress?.Report(enabledServers.Count > 0 ? ((i + 1) * 60.0) / enabledServers.Count : 60.0);
            }

            allSources = allSources
                .GroupBy(s => s.SourceId, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            try
            {
                await _identifier.ResolveAsync(allSources, cfg, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "MergerFin movie identification failed");
            }

            progress?.Report(70.0);
            _store.ReplaceAll(allSources, string.Join("; ", errors));

            if (!string.IsNullOrWhiteSpace(cfg.StrmOutputPath))
            {
                var unidentified = WriteStrmStubsForRemoteOnlyItems(cfg, allSources, ct);
                if (cfg.UseRemotePosterFallback)
                {
                    await WriteRemotePostersAsync(cfg, unidentified, ct).ConfigureAwait(false);
                }

                var withoutImage = await BackfillStrmRuntimesAsync(cfg.StrmOutputPath, ct).ConfigureAwait(false);
                if (cfg.UseRemoteEpisodeImages)
                {
                    await WriteRemoteEpisodeImagesAsync(cfg, withoutImage, ct).ConfigureAwait(false);
                }

            }

            progress?.Report(85.0);
            if (cfg.TagItemsWithServerName || !string.Equals(cfg.ServerBadgeMode, "none", StringComparison.OrdinalIgnoreCase))
            {
                await SyncServerOriginTagsAsync(cfg, ct).ConfigureAwait(false);
            }

            _store.SetRunInfo(runStart, modes.Count > 0 ? string.Join(", ", modes) : "local");
            progress?.Report(100.0);
        }
        finally
        {
            _store.SaveState();
            _isRunning = false;
        }
    }

    /// <summary>A change of URL or library routing forces a full re-index of that server.</summary>
    private static string ServerFingerprint(RemoteServerConfig srv)
    {
        var sb = new StringBuilder();
        sb.Append(srv.BaseUrl.Trim().TrimEnd('/').ToLowerInvariant());
        foreach (var m in (srv.LibraryMappings ?? []).OrderBy(m => m.RemoteLibraryId, StringComparer.Ordinal))
        {
            sb.Append('|').Append(m.RemoteLibraryId).Append('=').Append(m.RemoteLibraryName).Append('>').Append(m.TargetFolder);
        }

        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    private async Task<List<IndexedRemoteSource>> SyncServerItemsAsync(
        RemoteServerConfig srv,
        List<IndexedRemoteSource> previous,
        List<string> errors,
        DateTime? since,
        HashSet<string> seenItemIds,
        CancellationToken ct)
    {
        List<RemoteVirtualFolderDto> libraries = [];
        try
        {
            libraries = await _client.FetchVirtualFoldersAsync(srv, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            // Only a key that cannot list libraries justifies the global fallback. A network error or
            // timeout must fail the whole server: the global fallback routes every item to Movies/Shows,
            // which would move (delete + recreate) all Anime / custom-folder .strm files.
            _logger.LogDebug(ex, "MergerFin cannot list /Library/VirtualFolders on {Server}; falling back to global sync", srv.Name);
        }

        if (libraries.Count == 0)
        {
            return await SyncScopeItemsAsync(srv, parentId: null, remoteLibraryName: string.Empty, explicitTargetFolder: string.Empty, includeSeries: true, seenMediaSourceIds: null, since, seenItemIds, ct).ConfigureAwait(false);
        }

        var result = new List<IndexedRemoteSource>();
        var seenMediaSourceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var lib in libraries)
        {
            ct.ThrowIfCancellationRequested();
            var (targetFolder, ignored) = ResolveLibraryTarget(srv, lib);
            if (ignored)
            {
                _logger.LogDebug("MergerFin skipping ignored remote library '{Library}' on {Server}", lib.Name, srv.Name);
                continue;
            }

            var includeSeries = !string.Equals(lib.CollectionType, "movies", StringComparison.OrdinalIgnoreCase);
            try
            {
                var libSources = await SyncScopeItemsAsync(
                    srv,
                    parentId: lib.ItemId,
                    remoteLibraryName: lib.Name,
                    explicitTargetFolder: targetFolder,
                    includeSeries: includeSeries,
                    seenMediaSourceIds: seenMediaSourceIds,
                    since,
                    seenItemIds,
                    ct).ConfigureAwait(false);
                result.AddRange(libSources);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Keep this library's last-known items instead of silently dropping them.
                var kept = previous
                    .Where(p => string.Equals(p.RemoteLibraryName, lib.Name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                result.AddRange(kept);
                _logger.LogWarning(ex, "MergerFin failed syncing remote library '{Library}' on {Server}; keeping {Count} last-known sources", lib.Name, srv.Name, kept.Count);
                errors.Add($"{srv.Name}/{lib.Name}: {ex.Message} (kept {kept.Count} last-known items)");
            }
        }

        return result;
    }

    /// <summary>
    /// A sudden large drop of a server's items is far more likely a remote glitch (library being rebuilt,
    /// drive not mounted, partial answer) than a real mass deletion. Keep the previous items until the drop
    /// has been confirmed by several consecutive syncs.
    /// </summary>
    private List<IndexedRemoteSource> ApplyMassRemovalGuard(
        PluginConfiguration cfg,
        RemoteServerConfig srv,
        List<IndexedRemoteSource> previous,
        List<IndexedRemoteSource> current,
        List<string> errors)
    {
        const int minimumItemsForGuard = 50;
        var pct = Math.Clamp(cfg.MassRemovalGuardPercent, 0, 100);
        var previousLive = previous.Count(p => p.MissingSinceUtc == null);
        var threshold = previousLive * (100 - pct) / 100.0;

        if (pct == 0 || previousLive < minimumItemsForGuard || current.Count >= threshold)
        {
            _massRemovalStreak.TryRemove(srv.Id, out _);
            return current;
        }

        var streak = _massRemovalStreak.AddOrUpdate(srv.Id, 1, (_, n) => n + 1);
        var needed = Math.Max(1, cfg.MassRemovalConfirmSyncs);
        if (streak >= needed)
        {
            _logger.LogWarning(
                "MergerFin: {Server} dropped from {Previous} to {Current} items for {Streak} consecutive syncs; applying the removal",
                srv.Name, previousLive, current.Count, streak);
            _massRemovalStreak.TryRemove(srv.Id, out _);
            return current;
        }

        _logger.LogWarning(
            "MergerFin: {Server} suddenly dropped from {Previous} to {Current} items; keeping previous items (confirmation {Streak}/{Needed})",
            srv.Name, previousLive, current.Count, streak, needed);
        errors.Add($"{srv.Name}: suspicious drop {previousLive} -> {current.Count} items, removal on hold ({streak}/{needed})");

        // Keep everything known before, plus anything genuinely new.
        var currentIds = new HashSet<string>(current.Select(c => c.SourceId), StringComparer.OrdinalIgnoreCase);
        return current.Concat(previous.Where(p => !currentIds.Contains(p.SourceId))).ToList();
    }

    /// <summary>
    /// Items that vanished from a server are kept for <c>RemovalGraceHours</c> before being dropped, unless
    /// the same movie/episode is still offered by that server under a new source (file replaced/upgraded).
    /// </summary>
    private static List<IndexedRemoteSource> ApplyRemovalGrace(
        PluginConfiguration cfg,
        List<IndexedRemoteSource> previous,
        List<IndexedRemoteSource> current)
    {
        var grace = TimeSpan.FromHours(Math.Max(0, cfg.RemovalGraceHours));
        if (grace == TimeSpan.Zero || previous.Count == 0)
        {
            return current;
        }

        var currentIds = new HashSet<string>(current.Select(c => c.SourceId), StringComparer.OrdinalIgnoreCase);
        var currentIdentities = new HashSet<string>(current.SelectMany(IdentityKeys), StringComparer.OrdinalIgnoreCase);
        var now = DateTime.UtcNow;
        var result = new List<IndexedRemoteSource>(current);

        foreach (var p in previous)
        {
            if (currentIds.Contains(p.SourceId) || IdentityKeys(p).Any(currentIdentities.Contains))
            {
                continue;
            }

            p.MissingSinceUtc ??= now;
            if (now - p.MissingSinceUtc.Value < grace)
            {
                result.Add(p);
            }
        }

        return result;
    }

    private static IEnumerable<string> IdentityKeys(IndexedRemoteSource s)
    {
        var any = false;
        foreach (var k in RemoteCatalogStore.BuildLookupKeys(s.ItemType, s.ProviderIds, s.SeriesProviderIds, s.SeasonNumber, s.EpisodeNumber))
        {
            any = true;
            yield return k;
        }

        if (!any)
        {
            // Items without provider ids: fall back to title/year or series/season/episode.
            yield return string.Equals(s.ItemType, "Episode", StringComparison.OrdinalIgnoreCase)
                ? $"name:ep:{s.SeriesName}:s{s.SeasonNumber}e{s.EpisodeNumber}".ToLowerInvariant()
                : $"name:movie:{s.Title}:{s.ProductionYear}".ToLowerInvariant();
        }
    }

    private async Task<List<IndexedRemoteSource>> SyncScopeItemsAsync(
        RemoteServerConfig srv,
        string? parentId,
        string remoteLibraryName,
        string explicitTargetFolder,
        bool includeSeries,
        HashSet<string>? seenMediaSourceIds,
        DateTime? since,
        HashSet<string> seenItemIds,
        CancellationToken ct)
    {
        var result = new List<IndexedRemoteSource>();

        // 1. Fetch Series first to map SeriesId -> ProviderIds for episode deduplication.
        var seriesProvidersById = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var seriesNameById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (includeSeries)
        {
            var seriesList = await _client.FetchAllItemsAsync(srv, ["Series"], ct, parentId).ConfigureAwait(false);
            foreach (var s in seriesList)
            {
                if (s.ProviderIds != null && s.ProviderIds.Count > 0)
                {
                    seriesProvidersById[s.Id] = new Dictionary<string, string>(s.ProviderIds, StringComparer.OrdinalIgnoreCase);
                }

                if (!string.IsNullOrWhiteSpace(s.Name))
                {
                    seriesNameById[s.Id] = s.Name;
                }
            }
        }

        // 2. Fetch Movies & Episodes with MediaSources + ProviderIds.
        var mediaItems = await _client.FetchAllItemsAsync(srv, ["Movie", "Episode"], ct, parentId, since).ConfigureAwait(false);
        foreach (var item in mediaItems)
        {
            seenItemIds.Add(item.Id);

            if (item.MediaSources == null || item.MediaSources.Count == 0)
            {
                continue;
            }

            // Mesh anti-loop guard: never re-index items that are themselves MergerFin .strm stubs on the remote server!
            if (IsMergerFinStrmItem(item))
            {
                continue;
            }

            var itemProviders = item.ProviderIds != null
                ? new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var seriesProviders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var seriesName = item.SeriesName ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(item.SeriesId))
            {
                if (seriesProvidersById.TryGetValue(item.SeriesId, out var sp))
                {
                    seriesProviders = sp;
                }

                if (string.IsNullOrWhiteSpace(seriesName) && seriesNameById.TryGetValue(item.SeriesId, out var sn))
                {
                    seriesName = sn;
                }
            }

            var resolvedTargetFolder = !string.IsNullOrWhiteSpace(explicitTargetFolder)
                ? explicitTargetFolder
                : (string.Equals(item.Type, "Movie", StringComparison.OrdinalIgnoreCase) ? "Movies" : "Shows");

            foreach (var ms in item.MediaSources)
            {
                if (string.IsNullOrWhiteSpace(ms.Id) || IsRelayedMediaSource(ms))
                {
                    continue;
                }

                if (seenMediaSourceIds != null && !seenMediaSourceIds.Add(ms.Id))
                {
                    continue;
                }

                var streams = (ms.MediaStreams ?? []).Select(st => new IndexedMediaStream
                {
                    Type = st.Type,
                    Index = st.Index,
                    Codec = st.Codec ?? string.Empty,
                    CodecTag = st.CodecTag,
                    Language = st.Language ?? string.Empty,
                    Title = st.Title ?? string.Empty,
                    DisplayTitle = st.DisplayTitle ?? string.Empty,
                    Profile = st.Profile,
                    Level = st.Level,
                    BitDepth = st.BitDepth,
                    PixelFormat = st.PixelFormat,
                    ChannelLayout = st.ChannelLayout,
                    AverageFrameRate = st.AverageFrameRate,
                    RealFrameRate = st.RealFrameRate,
                    AspectRatio = st.AspectRatio,
                    ColorRange = st.ColorRange,
                    ColorSpace = st.ColorSpace,
                    ColorTransfer = st.ColorTransfer,
                    ColorPrimaries = st.ColorPrimaries,
                    DvVersionMajor = st.DvVersionMajor,
                    DvVersionMinor = st.DvVersionMinor,
                    DvProfile = st.DvProfile,
                    DvLevel = st.DvLevel,
                    RpuPresentFlag = st.RpuPresentFlag,
                    ElPresentFlag = st.ElPresentFlag,
                    BlPresentFlag = st.BlPresentFlag,
                    DvBlSignalCompatibilityId = st.DvBlSignalCompatibilityId,
                    Hdr10PlusPresentFlag = st.Hdr10PlusPresentFlag,
                    IsInterlaced = st.IsInterlaced,
                    IsAnamorphic = st.IsAnamorphic,
                    IsAVC = st.IsAVC,
                    RefFrames = st.RefFrames,
                    IsDefault = st.IsDefault,
                    IsForced = st.IsForced,
                    IsHearingImpaired = st.IsHearingImpaired,
                    IsOriginal = st.IsOriginal,
                    IsExternal = st.IsExternal,
                    Width = st.Width,
                    Height = st.Height,
                    BitRate = st.BitRate,
                    Channels = st.Channels,
                    SampleRate = st.SampleRate
                }).ToList();

                result.Add(new IndexedRemoteSource
                {
                    SourceId = RemoteCatalogStore.DeterministicSourceId(srv.Id, ms.Id),
                    ServerId = srv.Id,
                    ServerName = srv.Name,
                    ServerPriority = srv.Priority,
                    ItemType = item.Type,
                    RemoteItemId = item.Id,
                    RemoteMediaSourceId = ms.Id,
                    Title = item.Name,
                    ProductionYear = item.ProductionYear,
                    SeriesName = seriesName,
                    SeasonNumber = item.ParentIndexNumber,
                    EpisodeNumber = item.IndexNumber,
                    ProviderIds = itemProviders,
                    SeriesProviderIds = seriesProviders,
                    Label = BuildSourceLabel(srv.Name, ms, streams),
                    Container = ms.Container ?? string.Empty,
                    Size = ms.Size ?? 0,
                    Bitrate = ms.Bitrate ?? 0,
                    RunTimeTicks = ms.RunTimeTicks ?? item.RunTimeTicks ?? 0,
                    TargetFolder = resolvedTargetFolder,
                    RemoteLibraryName = remoteLibraryName,
                    RemoteSeriesId = item.SeriesId ?? string.Empty,
                    RemoteSeasonId = item.SeasonId ?? string.Empty,
                    HasRemotePoster = item.ImageTags != null && item.ImageTags.ContainsKey("Primary"),
                    Streams = streams
                });
            }
        }

        return result;
    }

    /// <summary>
    /// Automatically determines the default output subfolder ("Anime", "Movies", "Shows", or "" for mixed per-item routing)
    /// from a remote Jellyfin library's name and collection type.
    /// </summary>
    public static string DetectDefaultTargetFolder(string? libraryName, string? collectionType)
    {
        var normalized = NormalizeForMatch(libraryName);
        if (!string.IsNullOrEmpty(normalized) &&
            (normalized.Contains("anime", StringComparison.Ordinal) ||
             normalized.Contains("japanim", StringComparison.Ordinal)))
        {
            return "Anime";
        }

        if (string.Equals(collectionType, "movies", StringComparison.OrdinalIgnoreCase))
        {
            return "Movies";
        }

        if (string.Equals(collectionType, "tvshows", StringComparison.OrdinalIgnoreCase))
        {
            return "Shows";
        }

        return string.Empty;
    }

    private static (string TargetFolder, bool Ignored) ResolveLibraryTarget(RemoteServerConfig srv, RemoteVirtualFolderDto lib)
    {
        var mappings = srv.LibraryMappings;
        if (mappings != null && mappings.Count > 0)
        {
            var match = mappings.FirstOrDefault(m =>
                !string.IsNullOrWhiteSpace(m.RemoteLibraryId) &&
                string.Equals(m.RemoteLibraryId.Trim(), lib.ItemId, StringComparison.OrdinalIgnoreCase));

            match ??= mappings.FirstOrDefault(m =>
                !string.IsNullOrWhiteSpace(m.RemoteLibraryName) &&
                string.Equals(m.RemoteLibraryName.Trim(), lib.Name, StringComparison.OrdinalIgnoreCase));

            if (match != null)
            {
                var target = (match.TargetFolder ?? string.Empty).Trim();
                if (string.Equals(target, "ignore", StringComparison.OrdinalIgnoreCase))
                {
                    return (string.Empty, true);
                }

                if (!string.IsNullOrWhiteSpace(target) &&
                    !string.Equals(target, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    return (SanitizeFolderSegment(target), false);
                }
            }
        }

        return (DetectDefaultTargetFolder(lib.Name, lib.CollectionType), false);
    }

    private static string NormalizeForMatch(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var decomposed = raw.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    private static string SanitizeFolderSegment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var cleaned = SanitizeFileName(raw).Replace("..", string.Empty, StringComparison.Ordinal).Trim();
        return cleaned;
    }

    private static bool IsMergerFinStrmItem(RemoteItemDto item)
    {
        var path = item.Path ?? string.Empty;
        if (path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            if (path.Contains("mergerfin", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // If all media sources of a .strm item are HTTP/MergerFin relays, never re-index it.
            if (item.MediaSources != null && item.MediaSources.All(IsRelayedMediaSource))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRelayedMediaSource(RemoteMediaSourceDto ms)
    {
        if (ms.Id.StartsWith("mf_", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var path = ms.Path ?? string.Empty;
        if (path.Contains("/MergerFin/Stream/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (ms.IsRemote && string.Equals(ms.Protocol, "Http", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string BuildSourceLabel(string serverName, RemoteMediaSourceDto ms, List<IndexedMediaStream> streams)
    {
        var video = streams.FirstOrDefault(s => string.Equals(s.Type, "Video", StringComparison.OrdinalIgnoreCase));
        var parts = new List<string>();
        if (video?.Height is > 0)
        {
            parts.Add($"{video.Height}p");
        }

        if (!string.IsNullOrWhiteSpace(video?.Codec))
        {
            parts.Add(video.Codec.ToUpperInvariant());
        }

        if (ms.Bitrate is > 0)
        {
            var mbps = ms.Bitrate.Value / 1_000_000.0;
            parts.Add(string.Format(CultureInfo.InvariantCulture, "({0:0.0} Mbps)", mbps));
        }

        var detail = parts.Count > 0 ? string.Join(" ", parts) : (ms.Container ?? "Stream").ToUpperInvariant();
        return $"[{serverName}] {detail}";
    }

    /// <summary>
    /// Writes one .strm per remote-only movie/episode, removes stale ones, and tells Jellyfin which folders
    /// changed. Returns the folders of movies that are still unidentified (for the poster fallback).
    /// </summary>
    private List<(string Dir, IndexedRemoteSource Src)> WriteStrmStubsForRemoteOnlyItems(PluginConfiguration cfg, List<IndexedRemoteSource> allSources, CancellationToken ct)
    {
        var unidentified = new List<(string Dir, IndexedRemoteSource Src)>();
        var root = cfg.StrmOutputPath.Trim();
        if (string.IsNullOrWhiteSpace(root))
        {
            return unidentified;
        }

        try
        {
            Directory.CreateDirectory(root);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MergerFin cannot create StrmOutputPath {Path}", root);
            return unidentified;
        }

        var localBase = (cfg.LocalBaseUrl ?? "http://127.0.0.1:8096").Trim().TrimEnd('/');

        // Collect all local (non-STRM) item keys so we NEVER create a .strm duplicate for a movie/episode already on disk.
        var localKeys = cfg.SkipLocalDuplicatesInStrm ? CollectLocalNonStrmKeys(root) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var writtenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var handledCanonicalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // If any server places a canonical item in a specialized library (e.g. "Anime" or custom folder)
        // while another server leaves it in default "Shows"/"Movies", prefer the specialized folder.
        var specializedFolderByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in allSources.OrderBy(s => s.ServerPriority))
        {
            var folder = SanitizeFolderSegment(src.TargetFolder);
            if (string.IsNullOrWhiteSpace(folder) ||
                string.Equals(folder, "Movies", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(folder, "Shows", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var k in RemoteCatalogStore.BuildLookupKeys(
                src.ItemType, src.ProviderIds, src.SeriesProviderIds, src.SeasonNumber, src.EpisodeNumber))
            {
                specializedFolderByKey.TryAdd(k, folder);
            }
        }

        // Items in their removal grace period come last: a live copy on another server wins the .strm.
        foreach (var src in allSources.OrderBy(s => s.MissingSinceUtc.HasValue).ThenBy(s => s.ServerPriority).ThenByDescending(s => s.Bitrate))
        {
            ct.ThrowIfCancellationRequested();

            var keys = RemoteCatalogStore.BuildLookupKeys(
                src.ItemType, src.ProviderIds, src.SeriesProviderIds, src.SeasonNumber, src.EpisodeNumber).ToList();

            // Skip if already present locally (MergerFinMediaSourceProvider will inject it as an extra version!).
            if (keys.Any(k => localKeys.Contains(k)))
            {
                continue;
            }

            // Write only one .strm stub per canonical movie/episode (extra versions from other servers are injected by IMediaSourceProvider!).
            var canonicalKey = keys.FirstOrDefault() ?? src.SourceId;
            if (!handledCanonicalKeys.Add(canonicalKey))
            {
                continue;
            }

            string? preferredFolder = null;
            foreach (var k in keys)
            {
                if (specializedFolderByKey.TryGetValue(k, out var sf))
                {
                    preferredFolder = sf;
                    break;
                }
            }

            string? strmPath = BuildStrmFilePath(root, src, preferredFolder);
            if (string.IsNullOrWhiteSpace(strmPath))
            {
                continue;
            }

            var strmUrl = $"{localBase}/MergerFin/Stream/{src.SourceId}";
            try
            {
                var dir = Path.GetDirectoryName(strmPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                var existed = File.Exists(strmPath);
                if (!existed || !string.Equals(File.ReadAllText(strmPath).Trim().TrimStart('\uFEFF'), strmUrl, StringComparison.Ordinal))
                {
                    File.WriteAllText(strmPath, strmUrl + "\n", utf8NoBom);
                    if (!existed)
                    {
                        changedPaths.Add(strmPath);
                    }
                }

                writtenFiles.Add(Path.GetFullPath(strmPath));

                if (!string.IsNullOrEmpty(dir) &&
                    string.Equals(src.ItemType, "Movie", StringComparison.OrdinalIgnoreCase) &&
                    keys.Count == 0)
                {
                    unidentified.Add((dir, src));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MergerFin failed writing .strm file {Path}", strmPath);
            }
        }

        // Clean up stale .strm files, then every item folder left without any .strm (with whatever we or
        // Jellyfin put next to it: nfo, poster...). Top-level category folders (Movies/, Shows/, Anime/) stay.
        try
        {
            foreach (var existing in Directory.EnumerateFiles(root, "*.strm", SearchOption.AllDirectories))
            {
                if (!writtenFiles.Contains(Path.GetFullPath(existing)))
                {
                    File.Delete(existing);
                    File.Delete(EpisodeImagePath(existing));
                    changedPaths.Add(existing);
                }
            }

            CleanupItemFoldersWithoutStrm(root);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MergerFin stale .strm cleanup warning in {Path}", root);
        }

        ReportChangesToJellyfin(root, changedPaths);
        return unidentified;
    }

    /// <summary>
    /// Asks Jellyfin to look at the folders that changed only, instead of waiting for a library scan.
    /// </summary>
    private void ReportChangesToJellyfin(string root, HashSet<string> changedPaths)
    {
        if (changedPaths.Count == 0)
        {
            return;
        }

        // A category folder Jellyfin does not know yet (library created while it was empty, new Anime/ folder):
        // path reports would find no parent item to refresh, so ask for a library scan instead.
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var categories = changedPaths
            .Select(p => Path.GetFullPath(p))
            .Where(p => p.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            .Select(p => p[fullRoot.Length..].Split(Path.DirectorySeparatorChar)[0])
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        if (categories.Any(c => _libraryManager.FindByPath(Path.Combine(root, c), true) == null))
        {
            if (!_libraryManager.IsScanRunning)
            {
                _libraryManager.QueueLibraryScan();
            }

            _logger.LogInformation("MergerFin: {Count} .strm change(s); new folder for Jellyfin, library scan queued", changedPaths.Count);
            return;
        }

        // Too many changes (first sync, big routing change): report the category folders instead.
        IEnumerable<string> toReport = changedPaths.Count <= 300
            ? changedPaths
            : Directory.EnumerateDirectories(root).ToList();

        foreach (var path in toReport)
        {
            try
            {
                _libraryMonitor.ReportFileSystemChanged(path);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "MergerFin could not report change of {Path}", path);
            }
        }

        _logger.LogInformation("MergerFin: {Count} .strm change(s) reported to Jellyfin", changedPaths.Count);
    }

    /// <summary>
    /// Unidentified remote movies: put the remote server's poster next to the .strm so Jellyfin shows it.
    /// </summary>
    private async Task WriteRemotePostersAsync(PluginConfiguration cfg, List<(string Dir, IndexedRemoteSource Src)> folders, CancellationToken ct)
    {
        var written = 0;
        foreach (var (dir, src) in folders)
        {
            ct.ThrowIfCancellationRequested();
            if (!src.HasRemotePoster ||
                File.Exists(Path.Combine(dir, "poster.jpg")) ||
                File.Exists(Path.Combine(dir, "folder.jpg")))
            {
                continue;
            }

            var srv = cfg.Servers.FirstOrDefault(s => string.Equals(s.Id, src.ServerId, StringComparison.OrdinalIgnoreCase));
            if (srv == null)
            {
                continue;
            }

            try
            {
                if (await _client.DownloadPrimaryImageAsync(srv, src.RemoteItemId, Path.Combine(dir, "poster.jpg"), ct).ConfigureAwait(false))
                {
                    written++;
                    RefreshItemImages(dir);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "MergerFin could not fetch the remote poster of {Title}", src.Title);
            }
        }

        if (written > 0)
        {
            _logger.LogInformation("MergerFin reused {Count} remote poster(s) for unidentified movies", written);
        }
    }

    /// <summary>A new poster.jpg next to an existing item: let Jellyfin refresh that item's images.</summary>
    private void RefreshItemImages(string dir)
    {
        try
        {
            _libraryMonitor.ReportFileSystemChanged(Path.Combine(dir, "poster.jpg"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MergerFin could not refresh images in {Dir}", dir);
        }
    }

    private static void CleanupItemFoldersWithoutStrm(string root)
    {
        foreach (var category in Directory.EnumerateDirectories(root))
        {
            foreach (var itemDir in Directory.EnumerateDirectories(category))
            {
                try
                {
                    if (!Directory.EnumerateFiles(itemDir, "*.strm", SearchOption.AllDirectories).Any())
                    {
                        Directory.Delete(itemDir, recursive: true);
                        continue;
                    }

                    // Series: drop empty / strm-less season folders.
                    foreach (var sub in Directory.EnumerateDirectories(itemDir))
                    {
                        if (!Directory.EnumerateFiles(sub, "*.strm", SearchOption.AllDirectories).Any())
                        {
                            Directory.Delete(sub, recursive: true);
                        }
                    }
                }
                catch
                {
                    // Ignore transient filesystem locks during cleanup.
                }
            }
        }
    }

    private HashSet<string> CollectLocalNonStrmKeys(string strmRoot)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fullStrmRoot = Path.GetFullPath(strmRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            Recursive = true
        });

        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item.Path))
            {
                var fullItemPath = Path.GetFullPath(item.Path);
                if (fullItemPath.StartsWith(fullStrmRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (item is Movie)
            {
                foreach (var k in RemoteCatalogStore.BuildLookupKeys("Movie", item.ProviderIds))
                {
                    keys.Add(k);
                }
            }
            else if (item is Episode ep)
            {
                var seriesProviders = ep.Series?.ProviderIds;
                foreach (var k in RemoteCatalogStore.BuildLookupKeys("Episode", ep.ProviderIds, seriesProviders, ep.ParentIndexNumber, ep.IndexNumber))
                {
                    keys.Add(k);
                }
            }
        }

        return keys;
    }

    /// <summary>
    /// Fills in missing runtimes; returns the .strm episodes Jellyfin has no image for (same library pass).
    /// </summary>
    private async Task<List<Episode>> BackfillStrmRuntimesAsync(string strmRoot, CancellationToken ct)
    {
        var withoutImage = new List<Episode>();
        var fullStrmRoot = Path.GetFullPath(strmRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            Recursive = true
        });

        var updated = 0;
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(item.Path) ||
                !Path.GetFullPath(item.Path).StartsWith(fullStrmRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (item is Episode episode && !item.HasImage(ImageType.Primary, 0))
            {
                withoutImage.Add(episode);
            }

            if (item.RunTimeTicks is > 0)
            {
                continue;
            }

            List<IndexedRemoteSource> matches;
            if (item is Movie)
            {
                matches = _store.FindMatches("Movie", item.ProviderIds);
            }
            else if (item is Episode ep)
            {
                matches = _store.FindMatches("Episode", ep.ProviderIds, ep.Series?.ProviderIds, ep.ParentIndexNumber, ep.IndexNumber);
            }
            else
            {
                continue;
            }

            // No provider id to match on (unidentified title): the .strm itself names its exact source.
            var runtime = matches.FirstOrDefault(m => m.RunTimeTicks > 0)?.RunTimeTicks
                ?? _store.GetBySourceId(StrmSourceResolver.TryGetSourceId(item.Path) ?? string.Empty)?.RunTimeTicks
                ?? 0;
            if (runtime <= 0)
            {
                continue;
            }

            item.RunTimeTicks = runtime;
            try
            {
                await _libraryManager.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                updated++;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "MergerFin failed updating RunTimeTicks for {Name}", item.Name);
            }
        }

        if (updated > 0)
        {
            _logger.LogInformation("MergerFin backfilled RunTimeTicks on {Count} remote .strm items", updated);
        }

        return withoutImage;
    }

    /// <summary>
    /// Episodes the online providers have no still for: put the remote server's image next to the .strm
    /// ("name-thumb.jpg", read by Jellyfin as the episode image): its Primary, else Thumb, else the season poster.
    /// </summary>
    private async Task WriteRemoteEpisodeImagesAsync(PluginConfiguration cfg, List<Episode> episodes, CancellationToken ct)
    {
        const int maxPerRun = 100;
        var now = DateTime.UtcNow;
        var written = 0;
        foreach (var ep in episodes)
        {
            ct.ThrowIfCancellationRequested();
            if (written >= maxPerRun)
            {
                break;
            }

            if ((_episodeImageRetry.TryGetValue(ep.Id, out var retry) && now < retry) || !File.Exists(ep.Path))
            {
                continue;
            }

            var sourceId = StrmSourceResolver.TryGetSourceId(ep.Path);
            var src = sourceId == null ? null : _store.GetBySourceId(sourceId);
            var srv = src == null
                ? null
                : cfg.Servers.FirstOrDefault(s => s.Enabled && string.Equals(s.Id, src.ServerId, StringComparison.OrdinalIgnoreCase));
            if (src == null || srv == null)
            {
                continue;
            }

            _episodeImageRetry[ep.Id] = now + TimeSpan.FromHours(24);
            var dest = EpisodeImagePath(ep.Path);
            try
            {
                var ok = File.Exists(dest);
                foreach (var (id, type) in new[] { (src.RemoteItemId, "Primary"), (src.RemoteItemId, "Thumb"), (src.RemoteSeasonId, "Primary") })
                {
                    ok = ok || (!string.IsNullOrEmpty(id) && await _client.DownloadImageAsync(srv, id, type, dest, ct).ConfigureAwait(false));
                }

                if (!ok)
                {
                    continue;
                }

                written++;

                // This episode only, local files only: no online metadata refresh.
                _providerManager.QueueRefresh(
                    ep.Id,
                    new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                    {
                        MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
                        ImageRefreshMode = MetadataRefreshMode.ValidationOnly
                    },
                    RefreshPriority.Low);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "MergerFin could not fetch the remote image of {Path}", ep.Path);
            }
        }

        if (written > 0)
        {
            _logger.LogInformation("MergerFin reused {Count} remote episode image(s)", written);
        }
    }

    /// <summary>"…/Show S01E02.strm" -> "…/Show S01E02-thumb.jpg".</summary>
    internal static string EpisodeImagePath(string strmPath)
        => Path.Combine(Path.GetDirectoryName(strmPath) ?? string.Empty, Path.GetFileNameWithoutExtension(strmPath) + "-thumb.jpg");

    private async Task SyncServerOriginTagsAsync(PluginConfiguration cfg, CancellationToken ct)
    {
        var prefix = cfg.ServerTagPrefix ?? string.Empty;
        var localTagName = (cfg.LocalServerTag ?? string.Empty).Trim();
        var fullStrmRoot = !string.IsNullOrWhiteSpace(cfg.StrmOutputPath)
            ? Path.GetFullPath(cfg.StrmOutputPath.Trim()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar
            : string.Empty;

        // Collect all known MergerFin-managed server names so renamed/removed sources are cleaned up safely
        // without touching any unrelated user or metadata tags.
        var knownManagedRawNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in cfg.Servers)
        {
            if (!string.IsNullOrWhiteSpace(s.Name))
            {
                knownManagedRawNames.Add(s.Name.Trim());
            }
        }

        if (!string.IsNullOrWhiteSpace(localTagName))
        {
            knownManagedRawNames.Add(localTagName);
        }

        // Single pass over episodes to detect which series have real local files (and .strm fallback server names).
        var seriesWithLocalFiles = new HashSet<Guid>();
        var seriesStrmFallbackServers = new Dictionary<Guid, HashSet<string>>();
        var episodes = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            Recursive = true
        });

        foreach (var item in episodes)
        {
            if (item is not Episode ep)
            {
                continue;
            }

            var sid = ep.Series?.Id ?? Guid.Empty;
            if (sid == Guid.Empty)
            {
                continue;
            }

            if (!IsPathInsideStrmRoot(ep.Path, fullStrmRoot))
            {
                seriesWithLocalFiles.Add(sid);
            }
            else
            {
                var strmServer = ResolveServerNameFromStrmPath(_store, ep.Path);
                if (!string.IsNullOrWhiteSpace(strmServer))
                {
                    if (!seriesStrmFallbackServers.TryGetValue(sid, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        seriesStrmFallbackServers[sid] = set;
                    }

                    set.Add(strmServer);
                }
            }
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            Recursive = true
        });

        var originCache = new Dictionary<Guid, (bool HasLocalFile, List<string> RemoteServers)>(items.Count);
        var updated = 0;
        var matchedCount = 0;
        var failedCount = 0;
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();

            List<string> remoteServers;
            bool hasLocalFile;

            if (item is Movie)
            {
                hasLocalFile = !string.IsNullOrWhiteSpace(item.Path) && !IsPathInsideStrmRoot(item.Path, fullStrmRoot);
                remoteServers = _store.FindServerNamesForMovie(item.ProviderIds);
                if (remoteServers.Count == 0 && IsPathInsideStrmRoot(item.Path, fullStrmRoot))
                {
                    var fallback = ResolveServerNameFromStrmPath(_store, item.Path);
                    if (!string.IsNullOrWhiteSpace(fallback))
                    {
                        remoteServers = [fallback];
                    }
                }
            }
            else if (item is Series)
            {
                hasLocalFile = seriesWithLocalFiles.Contains(item.Id);
                remoteServers = _store.FindServerNamesForSeries(item.ProviderIds);
                if (remoteServers.Count == 0 && seriesStrmFallbackServers.TryGetValue(item.Id, out var fallbackSet))
                {
                    remoteServers = fallbackSet.ToList();
                }
            }
            else
            {
                continue;
            }

            originCache[item.Id] = (hasLocalFile, remoteServers);
            if (remoteServers.Count > 0)
            {
                matchedCount++;
            }

            if (!cfg.TagItemsWithServerName)
            {
                continue;
            }

            var desiredManagedTags = new List<string>();
            var desiredSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (hasLocalFile && !string.IsNullOrWhiteSpace(localTagName))
            {
                var formattedLocal = FormatServerTag(prefix, localTagName);
                if (desiredSeen.Add(formattedLocal))
                {
                    desiredManagedTags.Add(formattedLocal);
                }
            }

            foreach (var srvName in remoteServers)
            {
                var formatted = FormatServerTag(prefix, srvName);
                if (desiredSeen.Add(formatted))
                {
                    desiredManagedTags.Add(formatted);
                }
            }

            var existingTags = item.Tags ?? [];
            var nextTags = new List<string>(existingTags.Length + desiredManagedTags.Count);
            var nextSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var tag in existingTags)
            {
                if (string.IsNullOrWhiteSpace(tag))
                {
                    continue;
                }

                if (IsMergerFinManagedTag(tag, prefix, knownManagedRawNames))
                {
                    continue;
                }

                if (nextSeen.Add(tag))
                {
                    nextTags.Add(tag);
                }
            }

            foreach (var desired in desiredManagedTags)
            {
                if (nextSeen.Add(desired))
                {
                    nextTags.Add(desired);
                }
            }

            if (TagsAreEqual(existingTags, nextTags))
            {
                continue;
            }

            item.Tags = nextTags.ToArray();
            try
            {
                await _libraryManager.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                updated++;
            }
            catch (Exception ex)
            {
                failedCount++;
                if (failedCount <= 5)
                {
                    _logger.LogWarning(ex, "MergerFin failed updating server origin tags for {Name}", item.Name);
                }
            }
        }

        _store.ReplaceItemOriginCache(originCache);
        _logger.LogInformation(
            "MergerFin server-origin sync complete: scanned {Total} movies/series, matched {Matched} remote items, updated tags on {Updated} (errors: {Errors})",
            items.Count,
            matchedCount,
            updated,
            failedCount);
    }

    internal static bool IsPathInsideStrmRoot(string? itemPath, string fullStrmRoot)
    {
        if (string.IsNullOrWhiteSpace(itemPath))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(fullStrmRoot))
        {
            try
            {
                if (Path.GetFullPath(itemPath).StartsWith(fullStrmRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // Fall back to extension check below.
            }
        }

        return itemPath.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) &&
               itemPath.Contains("mergerfin", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ResolveServerNameFromStrmPath(RemoteCatalogStore store, string? strmPath)
    {
        var sourceId = StrmSourceResolver.TryGetSourceId(strmPath);
        return sourceId != null ? store.GetBySourceId(sourceId)?.ServerName : null;
    }

    private static string FormatServerTag(string prefix, string rawName)
    {
        return string.IsNullOrEmpty(prefix) ? rawName.Trim() : prefix + rawName.Trim();
    }

    private static bool IsMergerFinManagedTag(string tag, string prefix, HashSet<string> knownManagedRawNames)
    {
        var trimmed = tag.Trim();
        if (!string.IsNullOrEmpty(prefix) && trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (knownManagedRawNames.Contains(trimmed))
        {
            return true;
        }

        // Tags written with an earlier prefix ("Source: Alix" before "Source : Alix", or a renamed prefix):
        // compare without spaces so the old spelling is replaced instead of piling up next to the new one.
        var compact = RemoveSpaces(trimmed);
        foreach (var name in knownManagedRawNames)
        {
            var n = RemoveSpaces(name);
            if (compact.EndsWith(n, StringComparison.OrdinalIgnoreCase))
            {
                var head = compact[..^n.Length];
                if (head.Equals(RemoveSpaces(prefix), StringComparison.OrdinalIgnoreCase) ||
                    head.Equals("source:", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string RemoveSpaces(string s) => string.Concat((s ?? string.Empty).Where(c => !char.IsWhiteSpace(c)));

    private static bool TagsAreEqual(string[] existing, List<string> next)
    {
        if (existing.Length != next.Count)
        {
            return false;
        }

        for (var i = 0; i < existing.Length; i++)
        {
            if (!string.Equals(existing[i], next[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string? BuildStrmFilePath(string root, IndexedRemoteSource src, string? preferredFolder = null)
    {
        var baseFolder = SanitizeFolderSegment(preferredFolder);
        if (string.IsNullOrWhiteSpace(baseFolder))
        {
            baseFolder = SanitizeFolderSegment(src.TargetFolder);
        }

        if (string.Equals(src.ItemType, "Movie", StringComparison.OrdinalIgnoreCase))
        {
            // Movies the remote never identified are named after their raw file name ("Twisters.mkv (2024)"):
            // use the TMDb title MergerFin found, or at least a cleaned-up title, so Jellyfin can match it.
            var (rawTitle, rawYear) = (src.Title, src.ProductionYear);
            if (src.ProviderIdsGuessed && !string.IsNullOrWhiteSpace(src.ResolvedTitle))
            {
                (rawTitle, rawYear) = (src.ResolvedTitle, src.ResolvedYear);
            }
            else if (!MovieIdentifier.HasRealIds(src))
            {
                var cleaned = MovieIdentifier.CleanTitle(src.Title, src.ProductionYear);
                if (!string.IsNullOrWhiteSpace(cleaned.Title))
                {
                    (rawTitle, rawYear) = cleaned;
                }
            }

            var title = SanitizeFileName(rawTitle);
            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var category = string.IsNullOrWhiteSpace(baseFolder) ? "Movies" : baseFolder;
            var yearPart = rawYear is > 1800 ? $" ({rawYear.Value})" : string.Empty;
            var idTag = BuildProviderTag(src.ProviderIds);
            var folder = $"{title}{yearPart}{idTag}";
            return Path.Combine(root, category, folder, $"{title}{yearPart}.strm");
        }

        if (string.Equals(src.ItemType, "Episode", StringComparison.OrdinalIgnoreCase))
        {
            var series = SanitizeFileName(src.SeriesName);
            if (string.IsNullOrWhiteSpace(series))
            {
                return null;
            }

            var category = string.IsNullOrWhiteSpace(baseFolder) ? "Shows" : baseFolder;
            var seasonNum = src.SeasonNumber ?? 1;
            var epNum = src.EpisodeNumber ?? 1;
            var idTag = BuildProviderTag(src.SeriesProviderIds);
            var seriesFolder = $"{series}{idTag}";
            var seasonFolder = string.Format(CultureInfo.InvariantCulture, "Season {0:00}", seasonNum);
            var fileName = string.Format(CultureInfo.InvariantCulture, "{0} S{1:00}E{2:00}.strm", series, seasonNum, epNum);
            return Path.Combine(root, category, seriesFolder, seasonFolder, fileName);
        }

        return null;
    }

    private static string BuildProviderTag(IDictionary<string, string> providerIds)
    {
        if (providerIds.TryGetValue("Tmdb", out var tmdb) && !string.IsNullOrWhiteSpace(tmdb))
        {
            return $" [tmdbid-{SanitizeFileName(tmdb)}]";
        }

        if (providerIds.TryGetValue("Tvdb", out var tvdb) && !string.IsNullOrWhiteSpace(tvdb))
        {
            return $" [tvdbid-{SanitizeFileName(tvdb)}]";
        }

        if (providerIds.TryGetValue("Imdb", out var imdb) && !string.IsNullOrWhiteSpace(imdb))
        {
            return $" [imdbid-{SanitizeFileName(imdb)}]";
        }

        return string.Empty;
    }

    private static string SanitizeFileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw.Trim())
        {
            if (Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' || c == ':')
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Trim().TrimEnd('.');
    }
}
