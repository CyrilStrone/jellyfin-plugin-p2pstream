using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.P2PStream.Catalog;

/// <summary>
/// Hourly clean-up of titles that were added to the library by pressing Play on a virtual search card: removes the
/// ones nobody has watched for the configured number of days (favorites are always kept).
/// </summary>
public sealed class VirtualCleanupTask : IScheduledTask
{
    private readonly CatalogBuilder _builder;

    public VirtualCleanupTask(CatalogBuilder builder)
    {
        _builder = builder;
    }

    public string Name => "Clean up streamed titles";

    public string Key => "P2PStreamVirtualCleanup";

    public string Description => "Removes titles added by Play after the configured number of days without watching.";

    public string Category => "P2P Stream";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _builder.CleanUpPlayedImportsAsync(cancellationToken).ConfigureAwait(false);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromHours(1).Ticks
            }
        ];
    }
}
