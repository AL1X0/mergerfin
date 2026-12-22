using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.MergerFin.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MergerFin.Services;

/// <summary>
/// "Skip intro / credits" for .strm titles, without analysing anything here: the segments the friend's server
/// already computed for its own file are copied as they are (same file, same timeline).
/// </summary>
public class MergerFinSegmentProvider : IMediaSegmentProvider
{
    /// <summary>Segments rarely change once found; titles without any are asked again sooner (new analysis).</summary>
    private static readonly TimeSpan KeepFound = TimeSpan.FromDays(7);
    private static readonly TimeSpan KeepEmpty = TimeSpan.FromHours(20);
    private static readonly TimeSpan PauseAfterFailure = TimeSpan.FromMinutes(10);

    private readonly ILibraryManager _libraryManager;
    private readonly RemoteCatalogStore _store;
    private readonly UpstreamClient _client;
    private readonly ILogger<MergerFinSegmentProvider> _logger;
    private readonly ConcurrentDictionary<string, DateTime> _nextCheck = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _serverPausedUntil = new(StringComparer.OrdinalIgnoreCase);

    public MergerFinSegmentProvider(ILibraryManager libraryManager, RemoteCatalogStore store, UpstreamClient client, ILogger<MergerFinSegmentProvider> logger)
    {
        _libraryManager = libraryManager;
        _store = store;
        _client = client;
        _logger = logger;
    }

    public string Name => "MergerFin";

    public ValueTask<bool> Supports(BaseItem item)
        => ValueTask.FromResult(item is Movie or Episode && StrmSourceResolver.TryGetSourceId(item.Path) != null);

    public async Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(MediaSegmentGenerationRequest request, CancellationToken cancellationToken)
    {
        var existing = request.ExistingSegments ?? [];
        var sourceId = StrmSourceResolver.TryGetSourceId(_libraryManager.GetItemById(request.ItemId)?.Path);
        var src = sourceId == null ? null : _store.GetBySourceId(sourceId);
        var srv = src == null
            ? null
            : Plugin.Instance?.Configuration.Servers.FirstOrDefault(s => s.Enabled && string.Equals(s.Id, src.ServerId, StringComparison.OrdinalIgnoreCase));
        if (src == null || srv == null)
        {
            return existing;
        }

        var now = DateTime.UtcNow;
        var key = $"{request.ItemId:N}|{src.SourceId}";
        if ((_nextCheck.TryGetValue(key, out var next) && now < next) ||
            (_serverPausedUntil.TryGetValue(srv.Id, out var paused) && now < paused))
        {
            return existing;
        }

        try
        {
            var remote = await _client.FetchMediaSegmentsAsync(srv, src.RemoteItemId, cancellationToken).ConfigureAwait(false);
            var segments = Convert(remote, request.ItemId);
            _nextCheck[key] = now + (segments.Count > 0 ? KeepFound : KeepEmpty);
            return segments;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Unreachable server: keep what we have and do not wait for a timeout on each of its titles.
            _serverPausedUntil[srv.Id] = now + PauseAfterFailure;
            _logger.LogDebug(ex, "MergerFin could not read media segments from {Server}", srv.Name);
            return existing;
        }
    }

    internal static List<MediaSegmentDto> Convert(IEnumerable<RemoteMediaSegment> remote, Guid itemId)
    {
        return remote
            .Where(s => s.EndTicks > s.StartTicks && s.StartTicks >= 0)
            .Select(s => (Segment: s, Known: Enum.TryParse<MediaSegmentType>(s.Type, true, out var type), Type: type))
            .Where(x => x.Known && x.Type != MediaSegmentType.Unknown)
            .Select(x => new MediaSegmentDto
            {
                Id = Guid.NewGuid(),
                ItemId = itemId,
                Type = x.Type,
                StartTicks = x.Segment.StartTicks,
                EndTicks = x.Segment.EndTicks
            })
            .ToList();
    }

    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken)
    {
        var prefix = itemId.ToString("N") + "|";
        foreach (var key in _nextCheck.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            _nextCheck.TryRemove(key, out _);
        }

        return Task.CompletedTask;
    }
}
