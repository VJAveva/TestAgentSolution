using TestControllerGrpc.Editing;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.ViewModels;

// Edit rights (ContextMenu_Requirement.md P4): Pipeline_Edit per pipeline, Template_Edit for the Library,
// Pipeline_Author for whole-WatchList changes, and no edits while the pipeline runs.
public sealed partial class MainViewModel
{
    /// <summary>What editing <paramref name="node"/> changes; <paramref name="structural"/> means the node itself is added, moved or deleted.</summary>
    internal static EditTarget EditTargetFor(TreeNodeViewModel? node, bool structural = false)
    {
        if (node is null || node.NodeKind == NodeKinds.WatchList) return EditTarget.WholeWatchList;
        if (node.NodeKind is NodeKinds.TemplateList or NodeKinds.Template || node.OwningTemplateId is not null)
            return EditTarget.Template;
        if (structural && node.NodeKind == NodeKinds.WatchItem) return EditTarget.WholeWatchList;
        return FindWatchItemTag(node) is { } tag ? EditTarget.Pipeline(tag) : EditTarget.WholeWatchList;
    }

    public string? EditBlockedReasonFor(TreeNodeViewModel? node, bool structural = false) =>
        EditBlockedReason(EditTargetFor(node, structural));

    private string? EditBlockedReason(EditTarget target) =>
        EditAuthorization.BlockedReason(target, (p, r) => _capabilityChecker.Can(p, r), IsWatchItemRunning);

    private bool EnsureCanEdit(TreeNodeViewModel? node, bool structural = false) =>
        EnsureCanEdit(EditTargetFor(node, structural));

    private bool EnsureCanEdit(EditTarget target)
    {
        if (EditBlockedReason(target) is not { } reason) return true;
        AddLog($"Edit blocked: {reason}", LogSeverity.Warning);
        return false;
    }

    /// <summary>Disables Node Properties for the selected node when it may not be edited; re-run on every rights, lock or run change.</summary>
    private void RefreshActiveEditLock()
    {
        if (ActiveEditNode is { } node) node.EditBlockedReason = EditBlockedReasonFor(node) ?? "";
    }

    partial void OnActiveEditNodeChanged(TreeNodeViewModel? oldValue, TreeNodeViewModel? newValue)
    {
        if (_editDepth == 0) CommitFieldEdits();
        if (oldValue is not null) oldValue.EditBlockedReason = "";
        RefreshActiveEditLock();
    }

    // Typed fields reach the model on the next validation tick, so the Undo snapshot is taken at the first keystroke.
    private string? _fieldEditBefore;

    private void BeginFieldEdit()
    {
        if (_fieldEditBefore is not null || _editDepth > 0) return;
        _fieldEditBefore = _history.Begin(_config);
        NotifyHistoryChanged();
    }

    /// <summary>Seals typed field edits as one undoable step.</summary>
    private void CommitFieldEdits()
    {
        if (_fieldEditBefore is not { } before) return;
        _fieldEditBefore = null;
        WriteBackAll();
        _history.Commit(_config, "Edit properties", before);
        NotifyHistoryChanged();
    }
}
