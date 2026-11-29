using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MergerFin.Models;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MergerFin.Services;

/// <summary>
/// Watches the local library. When a real (non-.strm) movie or episode is added, re-identified or removed:
/// 1. tells every configured MergerFin peer right away (POST /MergerFin/Peer/Announce), so they fetch just
///    that change instead of waiting for their next sync;
/// 2. re-applies the catalog locally (a movie now on disk drops its .strm duplicate, a deleted local copy
///    gets its friend's .strm back) without any remote call.
/// Events are batched: one announcement per burst (a whole season arriving = one call).
/// </summary>
public class PeerAnnounceService : IHostedService, IDisposable
{
    private static readonly TimeSpan QuietDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(90);

    private readonly ILibraryManager _libraryManager;
    private readonly CatalogSyncService _sync;
    private readonly UpstreamClient _client;
    private readonly RemoteCatalogStore _store;
    private readonly IServerApplicationHost _host;
    private readonly ILogger<PeerAnnounceService> _logger;
    private readonly object _lock = new();
    private readonly HashSet<string> _changed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _removed = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _timer;
    private DateTime _firstEventUtc;

    public PeerAnnounceService(
        ILibraryManager libraryManager,
        CatalogSyncService sync,
        UpstreamClient client,
        RemoteCatalogStore store,
        IServerApplicationHost host,
        ILogger<PeerAnnounceService> logger)
    {
        _libraryManager = libraryManager;
        _sync = sync;
        _client = client;
        _store = store;
        _host = host;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => _ = FlushAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _libraryManager.ItemAdded += OnItemAdded;
        _libraryManager.ItemUpdated += OnItemUpdated;
        _libraryManager.ItemRemoved += OnItemRemoved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        _libraryManager.ItemUpdated -= OnItemUpdated;
        _libraryManager.ItemRemoved -= OnItemRemoved;
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _timer?.Dispose();
        GC.SuppressFinalize(this);
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e) => Track(e.Item, removed: false);

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e) => Track(e.Item, removed: true);

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        // Only identification changes matter to peers (new provider ids). MetadataEdit is excluded on purpose:
        // MergerFin's own tag updates use it and must not echo back and forth between servers.
        if ((e.UpdateReason & (ItemUpdateType.MetadataDownload | ItemUpdateType.MetadataImport)) != 0)
        {
            Track(e.Item, removed: false);
        }
    }

    private void Track(BaseItem? item, bool removed)
    {
        if (!IsRealLocalVideo(item))
        {
            return;
        }

        var id = item!.Id.ToString("N");
        lock (_lock)
        {
            if (removed)
            {
                _changed.Remove(id);
                _removed.Add(id);
            }
            else
            {
                _removed.Remove(id);
                _changed.Add(id);
            }

            var now = DateTime.UtcNow;
            if (_changed.Count + _removed.Count == 1)
            {
                _firstEventUtc = now;
            }

            // Wait for the burst to calm down, but never longer than MaxDelay after the first event.
            var due = QuietDelay;
            var left = MaxDelay - (now - _firstEventUtc);
            if (left < due)
            {
                due = left < TimeSpan.Zero ? TimeSpan.Zero : left;
            }

            _timer?.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    private static bool IsRealLocalVideo(BaseItem? item)
    {
        if (item is not (Movie or Episode) || item.IsVirtualItem || string.IsNullOrWhiteSpace(item.Path))
        {
            return false;
        }

        var cfg = Plugin.Instance?.Configuration;
        var strmRoot = cfg != null && !string.IsNullOrWhiteSpace(cfg.StrmOutputPath)
            ? Path.GetFullPath(cfg.StrmOutputPath.Trim()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar
            : string.Empty;
        return !CatalogSyncService.IsPathInsideStrmRoot(item.Path, strmRoot) &&
               !item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase);
    }

    private async Task FlushAsync()
    {
        List<string> changed, removed;
        lock (_lock)
        {
            changed = _changed.ToList();
            removed = _removed.ToList();
            _changed.Clear();
            _removed.Clear();
        }

        if (changed.Count == 0 && removed.Count == 0)
        {
            return;
        }

        // Locally: a movie now on disk replaces its .strm, a deleted local copy gets the friend's .strm back.
        _sync.Enqueue(SyncRequest.LocalOnly());

        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !cfg.AnnounceChangesToPeers)
        {
            return;
        }

        var announcement = new PeerAnnouncement
        {
            SenderSystemId = _host.SystemId,
            SenderName = _host.FriendlyName,
            Changed = changed,
            Removed = removed
        };

        foreach (var srv in cfg.Servers.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.BaseUrl) && !string.IsNullOrWhiteSpace(s.GetEffectiveApiKey())))
        {
            var state = _store.GetServerState(srv.Id);
            try
            {
                var ok = await _client.AnnounceAsync(srv, announcement, CancellationToken.None).ConfigureAwait(false);
                state.PeerPush = ok;
                if (ok == true)
                {
                    _logger.LogInformation(
                        "MergerFin announced {Changed} new/updated and {Removed} removed item(s) to {Server}",
                        changed.Count, removed.Count, srv.Name);
                }
                else
                {
                    _logger.LogDebug("MergerFin: {Server} does not accept announcements (older MergerFin)", srv.Name);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "MergerFin could not announce changes to {Server}", srv.Name);
            }
        }

        _store.SaveState();
    }
}
