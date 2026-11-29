using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.MergerFin.Models;

namespace Jellyfin.Plugin.MergerFin.Services;

public enum SyncMode
{
    /// <summary>No remote call for this server: keep its last-known items.</summary>
    None,

    /// <summary>Only items added/re-saved on the remote since the last run.</summary>
    Incremental,

    /// <summary>Every item of the server (also detects removals).</summary>
    Full
}

/// <summary>
/// What a sync run should do. Requests queued while a run is in progress are merged.
/// </summary>
public sealed class SyncRequest
{
    /// <summary>Servers to fetch; null = every enabled server; empty = none (local-only run).</summary>
    public HashSet<string>? ServerIds { get; private set; }

    public bool ForceFull { get; private set; }

    /// <summary>Remote item ids announced as removed, per server id.</summary>
    public Dictionary<string, HashSet<string>> Removed { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every server: incremental, or full where it is due.</summary>
    public static SyncRequest Auto() => new() { ServerIds = null };

    /// <summary>Full re-index of every server (the "Full sync" button).</summary>
    public static SyncRequest Full() => new() { ServerIds = null, ForceFull = true };

    /// <summary>No remote call: re-apply the catalog to the local library (.strm, tags).</summary>
    public static SyncRequest LocalOnly() => new() { ServerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) };

    /// <summary>A peer announced changes: fetch that server only, drop what it removed.</summary>
    public static SyncRequest ForServer(string serverId, IEnumerable<string>? removedRemoteItemIds = null)
    {
        var r = new SyncRequest { ServerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { serverId } };
        var removed = (removedRemoteItemIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        if (removed.Count > 0)
        {
            r.Removed[serverId] = new HashSet<string>(removed, StringComparer.OrdinalIgnoreCase);
        }

        return r;
    }

    public SyncRequest Merge(SyncRequest other)
    {
        var merged = new SyncRequest
        {
            ForceFull = ForceFull || other.ForceFull,
            ServerIds = ServerIds == null || other.ServerIds == null
                ? null
                : new HashSet<string>(ServerIds.Concat(other.ServerIds), StringComparer.OrdinalIgnoreCase)
        };

        foreach (var src in new[] { Removed, other.Removed })
        {
            foreach (var kv in src)
            {
                if (!merged.Removed.TryGetValue(kv.Key, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    merged.Removed[kv.Key] = set;
                }

                set.UnionWith(kv.Value);
            }
        }

        return merged;
    }

    public SyncMode ModeFor(string serverId, ServerSyncState state, string fingerprint, int fullSyncIntervalHours, DateTime? nowUtc = null)
    {
        if (ServerIds != null && !ServerIds.Contains(serverId))
        {
            return SyncMode.None;
        }

        if (ForceFull || state.LastFullUtc == null || state.LastFetchStartUtc == null ||
            !string.Equals(state.ConfigFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return SyncMode.Full;
        }

        var now = nowUtc ?? DateTime.UtcNow;
        return fullSyncIntervalHours <= 0 || now - state.LastFullUtc.Value >= TimeSpan.FromHours(fullSyncIntervalHours)
            ? SyncMode.Full
            : SyncMode.Incremental;
    }
}
