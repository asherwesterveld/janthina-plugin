using Jellyfin.Plugin.Janthina.Data;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Janthina.Tasks;

/// <summary>
/// Periodic maintenance task that prunes expired podcast subscription tombstones.
/// </summary>
public class JanthinaMaintenanceTask : IScheduledTask
{
    private readonly JanthinaStore _store;

    public JanthinaMaintenanceTask(JanthinaStore store)
    {
        _store = store;
    }

    public string Name => "Janthina Maintenance";

    public string Key => "JanthinaMaintenance";

    public string Description => "Prunes expired podcast subscription tombstones from the Janthina plugin store.";

    public string Category => "Janthina";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        var retentionDays = Plugin.Instance?.Configuration.TombstoneRetentionDays ?? 90;
        await _store.PruneOldTombstonesAsync(retentionDays).ConfigureAwait(false);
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
