using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Core.PipelineAssistant;

namespace TestControllerGrpc.ViewModels;

public sealed partial class MainViewModel
{
    private string? _revalidateAfterReload;

    public bool CanOpenAssistantAdmin => Features.PipelineAssistant && _capabilityChecker.Can(Permission.Pipeline_Author)
        && App.Services?.GetService<PipelineAssistantService>() is not null;

    [RelayCommand(CanExecute = nameof(CanOpenAssistantAdmin))]
    private void OpenAssistantAdmin()
    {
        if (!CanOpenAssistantAdmin) return;
        var vm = new PipelineAssistant.PipelineAssistantAdminViewModel(
            App.Services.GetRequiredService<PipelineAssistantService>(), _currentUserHolder);
        new Views.Dialogs.PipelineAssistantAdminWindow(vm) { Owner = FindOwnerWindow() }.ShowDialog();
    }

    /// <summary>An assistant write reloads the WatchList from disk, which would drop unsaved tree edits.</summary>
    internal void AttachAssistant(PipelineAssistantService assistant) => assistant.HasUnsavedEdits = () => IsDirty;

    /// <summary>The assistant wrote the WatchList; the file watcher reloads it, then Validate All re-checks the new tree.</summary>
    internal void RevalidateAfterNextReload(string reason) => Interlocked.Exchange(ref _revalidateAfterReload, reason);

    internal string? TakeRevalidationRequest() => Interlocked.Exchange(ref _revalidateAfterReload, null);

    private void RevalidateIfRequested()
    {
        if (TakeRevalidationRequest() is not { } reason) return;
        // Background runs after the Normal-priority tree rebuild the reload queued.
        Application.Current?.Dispatcher.InvokeAsync(() => RevalidateQuietly(reason), DispatcherPriority.Background);
    }
}
