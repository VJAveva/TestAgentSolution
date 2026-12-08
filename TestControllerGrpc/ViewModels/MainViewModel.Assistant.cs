using System.Windows;
using System.Windows.Threading;

namespace TestControllerGrpc.ViewModels;

public sealed partial class MainViewModel
{
    private string? _revalidateAfterReload;

    /// <summary>The assistant wrote the WatchList; the file watcher reloads it, then Validate All re-checks the new tree.</summary>
    internal void RevalidateAfterNextReload(string reason) => Interlocked.Exchange(ref _revalidateAfterReload, reason);

    private void RevalidateIfRequested()
    {
        if (Interlocked.Exchange(ref _revalidateAfterReload, null) is not { } reason) return;
        // Background runs after the Normal-priority tree rebuild the reload queued.
        Application.Current?.Dispatcher.InvokeAsync(() => RevalidateQuietly(reason), DispatcherPriority.Background);
    }
}
