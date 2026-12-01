using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.ViewModels;

/// <summary>
/// Validate All Pipelines: one Quick (or Full) check of every pipeline, a results window, and a badge per
/// pipeline in the tree. Quick re-runs on its own after import, Apply Changes and a parameter file reload.
/// </summary>
public sealed partial class MainViewModel
{
    private IPipelineValidator? _pipelineValidator;
    private ValidateAllViewModel? _validateAllVm;
    private Views.Dialogs.ValidateAllWindow? _validateAllWindow;
    private int _validationGeneration;

    private IPipelineValidator ValidatorInstance => _pipelineValidator ??= new PipelineValidator(_preflight);

    /// <summary>The newest result, from the window or a quiet re-run. Drives the tree badges.</summary>
    public ValidateAllResult? LastValidation { get; private set; }

    /// <summary>Quick by default; Shift+click runs Full (live path, agent and disk checks).</summary>
    [RelayCommand]
    private Task ValidateAll() =>
        ShowValidateAllAsync((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? ValidationMode.Full : ValidationMode.Quick);

    private async Task ShowValidateAllAsync(ValidationMode mode)
    {
        ValidateAllResult result;
        try
        {
            result = await RunValidationAsync(mode);
        }
        catch (Exception ex)
        {
            _appLogger.Error("ValidateAll", "Validate All failed to run", ex);
            AddLog($"Validate All failed to run: {ex.Message}", LogSeverity.Error);
            return;
        }

        if (_validateAllWindow is { IsLoaded: true } open && _validateAllVm is not null)
        {
            _validateAllVm.Update(result);
            open.Activate();
            return;
        }

        _validateAllVm = new ValidateAllViewModel(result, RunValidationAsync);
        _validateAllVm.NavigateRequested += NavigateToValidationProblem;
        _validateAllWindow = Views.Dialogs.ValidateAllWindow.Open(_validateAllVm, Application.Current?.MainWindow);
        _validateAllWindow.Closed += (_, _) =>
        {
            if (_validateAllVm is not null) _validateAllVm.NavigateRequested -= NavigateToValidationProblem;
            _validateAllVm = null;
            _validateAllWindow = null;
        };
    }

    /// <summary>Validates a copy of the WatchList off the UI thread, then applies the badges on it.</summary>
    private async Task<ValidateAllResult> RunValidationAsync(ValidationMode mode)
    {
        var generation = ++_validationGeneration;
        var snapshot = SnapshotConfig();
        var validator = ValidatorInstance;
        var result = await Task.Run(() => validator.ValidateAll(snapshot, mode));

        // An older run finishing late must not overwrite a newer result's badges.
        if (generation == _validationGeneration) ApplyValidation(result);
        AddLog($"Validate All ({result.Mode}): {result.Summary}.",
            result.ExitCode switch { 2 => LogSeverity.Error, 1 => LogSeverity.Warning, _ => LogSeverity.Success });
        return result;
    }

    /// <summary>Quick, no window, failures logged only. Edits keep flowing while it runs on a copy.</summary>
    private void RevalidateQuietly(string reason)
    {
        _ = RevalidateQuietlyAsync(reason);
    }

    private async Task RevalidateQuietlyAsync(string reason)
    {
        try
        {
            var generation = ++_validationGeneration;
            var snapshot = SnapshotConfig();
            var validator = ValidatorInstance;
            var result = await Task.Run(() => validator.ValidateAll(snapshot, ValidationMode.Quick));
            if (generation != _validationGeneration) return;

            ApplyValidation(result);
            // An open window in Quick mode follows along; a Full result there is not replaced by a Quick one.
            if (_validateAllVm is { IsFullMode: false } vm) vm.Update(result);
            _appLogger.Info("ValidateAll", $"Quick re-check after {reason}: {result.Summary}");
        }
        catch (Exception ex)
        {
            _appLogger.Warn("ValidateAll", $"Quick re-check after {reason} failed: {ex.Message}");
        }
    }

    private WatchListConfig SnapshotConfig()
    {
        var copy = WatchListXmlParser.DeserializeWatchList(WatchListXmlParser.SerializeWatchList(_config));
        if (copy is null) return _config;
        copy.FilePath = _config.FilePath;
        return copy;
    }

    private void ApplyValidation(ValidateAllResult result)
    {
        LastValidation = result;
        ApplyValidationBadges(WatchListRoot, result);
    }

    /// <summary>Sets FAIL/WARN badges on the pipeline nodes; OK, unknown or a null result clears them.</summary>
    internal static void ApplyValidationBadges(TreeNodeViewModel? root, ValidateAllResult? result)
    {
        if (root is null) return;

        // Duplicate tags are themselves a finding; the first row wins for the badge.
        var byTag = (result?.Pipelines ?? [])
            .GroupBy(p => p.Tag, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var node in root.Children.Where(c => c.NodeKind == NodeKinds.WatchItem))
        {
            if (!byTag.TryGetValue(node.Tag, out var row) || row.Status == PipelineReadiness.Ok)
            {
                node.ValidationStatus = "";
                node.ValidationTooltip = "";
                continue;
            }

            node.ValidationStatus = row.Status == PipelineReadiness.Fail ? "Fail" : "Warn";
            var lines = row.Problems
                .Where(p => p.Severity is PreflightStatus.Fail or PreflightStatus.Warn)
                .OrderBy(p => p.Severity == PreflightStatus.Fail ? 0 : 1)
                .Select(p => $"{(p.Severity == PreflightStatus.Fail ? "FAIL" : "WARN")}  {p.Message}")
                .ToList();
            node.ValidationTooltip = $"Validate All: {(row.Status == PipelineReadiness.Fail ? "blocked" : "warnings")}"
                + Environment.NewLine + string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>Selects the pipeline, or the step a problem names, in the WatchList tree.</summary>
    internal void NavigateToValidationProblem(string tag, string? step)
    {
        var pipeline = FindWatchItemNode(WatchListRoot, tag);
        if (pipeline is null)
        {
            AddLog($"Pipeline '{tag}' is no longer in the WatchList.", LogSeverity.Warning);
            return;
        }

        var target = FindStepNode(pipeline, ValidateAllViewModel.StepTarget(step)) ?? pipeline;
        target.IsSelected = true; // expands the ancestors
        ActivateWatchListNode(target);
        Application.Current?.MainWindow?.Activate();
    }

    /// <summary>Depth-first: the first Action, group, Ref or Initialize under the pipeline with that name.</summary>
    internal static TreeNodeViewModel? FindStepNode(TreeNodeViewModel pipeline, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        foreach (var child in pipeline.Children)
        {
            if (Names(child, name)) return child;
            var found = FindStepNode(child, name);
            if (found is not null) return found;
        }
        return null;

        static bool Names(TreeNodeViewModel node, string name) => node.NodeKind switch
        {
            NodeKinds.Action => Same(node.Tag, name) || (node.ModelObject is ActionConfig a && Same(a.ResolvedTag, name)),
            NodeKinds.ActionGroup or NodeKinds.Initialize => Same(node.Tag, name),
            NodeKinds.Ref => Same(node.CalledTemplateId, name),
            _ => false,
        };

        static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
