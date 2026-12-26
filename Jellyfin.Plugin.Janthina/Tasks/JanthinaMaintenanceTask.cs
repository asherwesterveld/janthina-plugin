using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Janthina.Tasks;

/// <summary>
/// Periodic maintenance task that runs SQLite store maintenance (tombstone, cache, and
/// telemetry pruning plus WAL/query optimization) and pulls Google Sheets request status updates.
/// </summary>
public class JanthinaMaintenanceTask : IScheduledTask
{
    private readonly JanthinaStore _store;
    private readonly GoogleSheetsSyncClient _sheets;

    public JanthinaMaintenanceTask(JanthinaStore store, GoogleSheetsSyncClient sheets)
    {
        _store = store;
        _sheets = sheets;
    }

    public string Name => "Janthina Maintenance";

    public string Key => "JanthinaMaintenance";

    public string Description => "Prunes expired podcast tombstones, stale caches, and old telemetry, optimizes SQLite, and syncs Google Sheets request statuses.";

    public string Category => "Janthina";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        var cfg = Plugin.Instance?.Configuration;
        var retentionDays = cfg?.TombstoneRetentionDays ?? 90;
        await _store.RunMaintenanceAsync(retentionDays, cancellationToken).ConfigureAwait(false);
        progress.Report(60);

        await _sheets.SyncAsync(_store, cfg?.GoogleSheetsWebhookUrl, cfg?.GoogleSheetsWebhookSecret,
            cancellationToken).ConfigureAwait(false);

        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.DailyTrigger,
                TimeOfDayTicks = TimeSpan.FromHours(3).Ticks
            }
        ];
    }
}
