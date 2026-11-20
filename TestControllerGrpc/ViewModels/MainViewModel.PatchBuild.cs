using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.ViewModels;

// Patch Build: Browse Patch / Save Patch to All Pipelines / current patches (PatchBuild requirement section 1 and 4).
public sealed partial class MainViewModel
{
    /// <summary>Choices for an ActionGroup / Ref "Run" box. Empty value = always (no RunWhen attribute).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> RunWhenOptions { get; } =
    [
        new("", "always"),
        new(RunWhenValues.EachPatch, "once per patch"),
        new(RunWhenValues.AnyPatch, "once if any patch"),
    ];

    /// <summary>
    /// Opens the folder picker with a fallback when the initial (network) folder is unreachable. Returns the picked
    /// folders, or an empty list when cancelled. Shared by Browse Build and Browse Patch.
    /// </summary>
    private IReadOnlyList<string> PickFolders(string title, string basePath, bool multiselect)
    {
        var dlg = new OpenFolderDialog
        {
            Title = title,
            Multiselect = multiselect,
            InitialDirectory = string.IsNullOrEmpty(basePath) || !Directory.Exists(basePath) ? "" : basePath,
        };

        try
        {
            if (dlg.ShowDialog() != true) return [];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            AddLog($"Initial directory unreachable ({basePath}), opening default location. Error: {ex.Message}", LogSeverity.Warning);
            dlg = new OpenFolderDialog { Title = title, Multiselect = multiselect };
            if (dlg.ShowDialog() != true) return [];
        }

        return multiselect ? dlg.FolderNames : [dlg.FolderName];
    }

    /// <summary>
    /// Picks one patch folder (or several, Ctrl+click, installed in name order) and saves the list to this pipeline's
    /// own entry. Writes only the patch key - never the product build.
    /// </summary>
    [RelayCommand]
    private void BrowsePatch()
    {
        if (ActiveEditNode?.ModelObject is not WatchItemConfig) return;
        var basePath = ActiveEditNode.PatchBuildBasePath;
        var picked = PickFolders("Select Patch Build Folder(s) - Ctrl+click for more than one", basePath, multiselect: true);
        if (picked.Count == 0) return;

        ActiveEditNode.PatchBuilds = PatchBuildStore.ListFor(picked, basePath);
        SavePatchToPipeline();
    }

    /// <summary>Saves the patch list as typed (edit it to reorder or remove a patch) to this pipeline's own entry.</summary>
    [RelayCommand]
    private void SavePatchToPipeline()
    {
        if (ActiveEditNode?.ModelObject is not WatchItemConfig wi || !EnsureCanEdit(ActiveEditNode)) return;
        using (BeginEdit("Patch settings")) ActiveEditNode.ApplyToModel();

        var result = PatchBuildStore.SaveToPipeline(wi, ActiveEditNode.PatchBuilds.Trim());
        AddLog(result.Message, result.Saved ? LogSeverity.Success : LogSeverity.Error);
        if (!result.Saved) return;

        IsDirty = true;
        LoadTokensFromConfig(_config);
        _ = RefreshCurrentPatchesAsync(ActiveEditNode);
    }

    /// <summary>
    /// Saves the patch list to GlobalVariables.json for every pipeline of this release. Refused for another release;
    /// pipelines that keep their own patch, have patching off or are another release are listed as not changed.
    /// </summary>
    [RelayCommand]
    private void SavePatchToAllPipelines()
    {
        if (ActiveEditNode?.ModelObject is not WatchItemConfig wi || !EnsureCanEdit(ActiveEditNode)) return;
        using (BeginEdit("Patch settings")) ActiveEditNode.ApplyToModel();

        var file = string.IsNullOrWhiteSpace(_config.GlobalVariablesFile)
            ? ParameterResolver.GlobalVariablesPath
            : _config.GlobalVariablesFile;
        var result = PatchBuildStore.SaveToAll(file, PatchBuildStore.ReleaseOf(wi), _config.WatchItems, ActiveEditNode.PatchBuilds.Trim());
        AddLog(result.Message, result.Saved ? LogSeverity.Success : LogSeverity.Error);
        if (!result.Saved)
        {
            MessageBox.Show(result.Message, "Save Patch to All Pipelines", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (result.NotChanged.Count > 0)
            AddLog($"Patch not applied to: {string.Join(", ", result.NotChanged)}", LogSeverity.Info);

        LoadTokensFromConfig(_config);
        _ = RefreshCurrentPatchesAsync(ActiveEditNode);
    }

    /// <summary>
    /// Fills the read-only "current patches" list and the editable list. Off the UI thread: finding each installer
    /// lists a folder on the patch share.
    /// </summary>
    private async Task RefreshCurrentPatchesAsync(TreeNodeViewModel node)
    {
        if (node.ModelObject is not WatchItemConfig wi) return;
        try
        {
            var (list, rows) = await Task.Run(() =>
            {
                var ctx = new PipelineExecutionContext { WatchItemTag = wi.Tag };
                ParameterResolver.LoadForWatchItem(ctx, wi);
                var current = ctx.Parameters.TryGetValue(wi.EffectivePatchBuildsField, out var v) ? v : "";
                return (current, PatchBuildStore.CurrentPatches(wi));
            });
            node.PatchBuilds = list;
            node.CurrentPatches = rows;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddLog($"Could not read patch builds for '{wi.Tag}': {ex.Message}", LogSeverity.Warning);
        }
    }
}
