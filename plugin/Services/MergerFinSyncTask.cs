using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.MergerFin.Services;

/// <summary>
/// Native Jellyfin Scheduled Task that syncs remote Jellyfin catalogs: incremental runs every 15 minutes, full re-index when due.
/// </summary>
public class MergerFinSyncTask : IScheduledTask
{
    private readonly CatalogSyncService _syncService;

    public MergerFinSyncTask(CatalogSyncService syncService)
    {
        _syncService = syncService;
    }

    public string Name => "Sync MergerFin Remote Servers";

    public string Key => "MergerFinCatalogSync";

    public string Description => "Fetches what changed on the remote Jellyfin servers (a full re-index runs every few hours) and updates remote versions.";

    public string Category => "MergerFin";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        return _syncService.SyncAllAsync(progress, cancellationToken);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromMinutes(15).Ticks
            }
        ];
    }
}
