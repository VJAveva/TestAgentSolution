using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

using TestControllerGrpc.Views.Dialogs;

namespace TestControllerGrpc.ViewModels;

// ?? Import/Export WatchItems + Templates ????????????????????????????
public sealed partial class MainViewModel
{
    // ???????????????????????????????????????????????????????????????
    // IMPORT WATCHITEMS (additive merge from another XML file)
    // ???????????????????????????????????????????????????????????????

    /// <summary>
    /// Import WatchItems from another XML file, merging them into the
    /// current config. Existing items with matching tags are updated
    /// (unless currently executing). New items are added.
    /// </summary>
    [RelayCommand]
    private void ImportWatchItems()
    {
        if (!EnsureCanEdit(Editing.EditTarget.WholeWatchList)) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "WatchList XML (*.xml)|*.xml|All Files|*.*",
            Title = "Import WatchItems"
        };
        if (dlg.ShowDialog() != true) return;

        using var edit = BeginEdit("Import WatchItems");
        try
        {
            var importedConfig = WatchListXmlParser.Load(dlg.FileName);
            foreach (var w in importedConfig.LoadWarnings) AddLog(w, LogSeverity.Warning);
            var imported = importedConfig.WatchItems;

            if (imported.Count == 0)
            {
                AddLog("Import: no WatchItems found in file.");
                return;
            }

            int added = 0, updated = 0, skipped = 0;
            foreach (var item in imported)
            {
                var existing = _config.WatchItems
                    .FirstOrDefault(w => string.Equals(w.Tag, item.Tag, StringComparison.OrdinalIgnoreCase));

                if (existing is not null)
                {
                    // Skip items that are currently executing
                    if (_sessionManager.HasActiveExecution(item.Tag))
                    {
                        AddLog($"? Skipped '{item.Tag}' - currently executing", LogSeverity.Warning);
                        skipped++;
                        continue;
                    }
                    var idx = _config.WatchItems.IndexOf(existing);
                    _config.WatchItems[idx] = item;
                    _watcherManager.AddOrUpdateWatcher(item);
                    updated++;
                }
                else
                {
                    _config.WatchItems.Add(item);
                    _watcherManager.AddOrUpdateWatcher(item);
                    added++;
                }
            }

            // Import templates too (if present and not duplicate)
            foreach (var template in importedConfig.Templates)
            {
                if (!_config.Templates.Any(t =>
                    string.Equals(t.ID, template.ID, StringComparison.OrdinalIgnoreCase)))
                {
                    _config.Templates.Add(template);
                }
            }

            // Update executor templates
            _executor.LoadConfig(_config);

            // INCREMENTAL tree update - insert new nodes, update replaced nodes
            // WITHOUT destroying existing TreeNodeViewModels (preserves execution status)
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (WatchListRoot is null) return;

                    foreach (var item in imported)
                    {
                        // Skip items that were skipped during import
                        if (!_config.WatchItems.Contains(item)) continue;

                        // Check if this item was a REPLACE (node already exists with same tag)
                        var existingNode = WatchListRoot.Children
                            .FirstOrDefault(c => string.Equals(c.Tag, item.Tag, StringComparison.OrdinalIgnoreCase));

                        if (existingNode is not null && !_sessionManager.HasActiveExecution(item.Tag))
                        {
                            // Replace the node in-place (remove old, insert new at same position)
                            var idx = WatchListRoot.Children.IndexOf(existingNode);
                            WatchListRoot.Children.Remove(existingNode);
                            var newNode = TreeNodeViewModel.FromWatchItem(item);
                            newNode.Parent = WatchListRoot;
                            if (idx >= 0 && idx <= WatchListRoot.Children.Count)
                                WatchListRoot.Children.Insert(idx, newNode);
                            else
                                WatchListRoot.Children.Add(newNode);
                        }
                        else if (existingNode is null)
                        {
                            // Brand new item - append to tree
                            var newNode = TreeNodeViewModel.FromWatchItem(item);
                            newNode.Parent = WatchListRoot;
                            WatchListRoot.Children.Add(newNode);
                        }
                        // else: item is currently executing - already skipped above,
                        // node stays as-is with its execution status
                    }

                    // Update template tree for any newly imported templates
                    if (importedConfig.Templates.Count > 0 && TemplateListRoot is not null)
                    {
                        // Only add templates that don't already have nodes
                        foreach (var t in importedConfig.Templates)
                        {
                            if (!TemplateListRoot.Children.Any(c =>
                                string.Equals(c.Tag, t.ID, StringComparison.OrdinalIgnoreCase)))
                            {
                                var tNode = TreeNodeViewModel.FromTemplate(t);
                                tNode.Parent = TemplateListRoot;
                                TemplateListRoot.Children.Add(tNode);
                            }
                        }
                        TemplateListRoot.RefreshDisplayText();
                    }

                    WatchListRoot.RefreshDisplayText();
                    RebuildTemplateIds();
                    RebuildFilterOptions();
                    LoadTokensFromConfig(_config);
                    ActiveWatchers = _watcherManager.ActiveWatcherCount;
                    // Here, not after the import: the new nodes must exist before their badges are set.
                    RevalidateQuietly("import");
                }
                catch (Exception ex)
                {
                    _appLogger.Error("UI", "Failed to update tree after WatchItem import", ex);
                }
            });

            IsDirty = true;

            var parts = new List<string>();
            if (added > 0) parts.Add($"{added} new");
            if (updated > 0) parts.Add($"{updated} updated");
            if (skipped > 0) parts.Add($"{skipped} skipped");
            AddLog($"? Imported {string.Join(", ", parts)} WatchItem(s) from {Path.GetFileName(dlg.FileName)}",
                LogSeverity.Success);
        }
        catch (Exception ex)
        {
            var fileName = Path.GetFileName(dlg.FileName);
            _appLogger.Error("Import", $"Failed to import WatchItems from '{dlg.FileName}': {ex.Message}", ex);
            AddLog($"❌ Import failed: {ex.Message}", LogSeverity.Error);
            ThemedMessageBox.Show(
                $"Failed to import WatchItems from '{fileName}'.\n\n{ex.GetType().Name}: {ex.Message}",
                "Import Failed",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    // ???????????????????????????????????????????????????????????????
    // EXPORT WATCHITEMS
    // ???????????????????????????????????????????????????????????????

    /// <summary>
    /// Exports the selected WatchItem (or all WatchItems if the root is selected)
    /// to a standalone XML file. Includes referenced Templates automatically.
    /// </summary>
    [RelayCommand]
    private void ExportWatchItems()
    {
        List<WatchItemConfig> itemsToExport;
        string defaultFileName;

        if (SelectedNode?.NodeKind == NodeKinds.WatchList)
        {
            WriteBackAll();
            itemsToExport = _config.WatchItems.ToList();
            defaultFileName = "WatchItems_All.xml";
        }
        else if (SelectedNode?.NodeKind == NodeKinds.WatchItem && SelectedNode.ModelObject is WatchItemConfig wi)
        {
            WriteBackAll();
            itemsToExport = [wi];
            defaultFileName = $"WatchItem_{wi.Tag}.xml";
        }
        else
        {
            AddLog("Select a WatchItem or the WatchList root to export.");
            return;
        }

        // Collect referenced templates
        var refIds = itemsToExport.SelectMany(WatchListXmlParser.CollectRefTemplateIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var referencedTemplates = _config.Templates
            .Where(t => refIds.Contains(t.ID))
            .ToList();

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "WatchList XML (*.xml)|*.xml",
            Title = "Export WatchItems",
            FileName = defaultFileName
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var xml = WatchListXmlParser.SerializeWatchItemsToXml(
                itemsToExport, referencedTemplates.Count > 0 ? referencedTemplates : null);
            File.WriteAllText(dlg.FileName, xml, Encoding.UTF8);

            AddLog($"? Exported {itemsToExport.Count} WatchItem(s)" +
                   (referencedTemplates.Count > 0
                       ? $" + {referencedTemplates.Count} referenced template(s)" : "") +
                   $" ? {Path.GetFileName(dlg.FileName)}", LogSeverity.Success);
        }
        catch (Exception ex)
        {
            AddLog($"? Export failed: {ex.Message}", LogSeverity.Error);
        }
    }

    // ???????????????????????????????????????????????????????????????
    // IMPORT TEMPLATES
    // ???????????????????????????????????????????????????????????????

    /// <summary>
    /// Import Templates from an XML file, merging them into the current config.
    /// Duplicate template IDs prompt the user to skip or replace.
    /// </summary>
    [RelayCommand]
    private void ImportTemplates()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "WatchList XML (*.xml)|*.xml|All Files|*.*",
            Title = "Import Templates"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var xml = File.ReadAllText(dlg.FileName);
            var imported = WatchListXmlParser.ParseTemplatesFromXml(xml);

            if (imported.Count == 0)
            {
                AddLog("Import: no Templates found in file.");
                return;
            }

            int added = 0, skipped = 0;
            foreach (var t in imported)
            {
                if (_config.Templates.Any(e =>
                    string.Equals(e.ID, t.ID, StringComparison.OrdinalIgnoreCase)))
                {
                    var result = ThemedMessageBox.Show(
                        $"Template '{t.ID}' already exists. Replace it?",
                        "Duplicate Template",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);

                    if (result == MessageBoxResult.No)
                    { skipped++; continue; }

                    // Remove existing
                    _config.Templates.RemoveAll(e =>
                        string.Equals(e.ID, t.ID, StringComparison.OrdinalIgnoreCase));
                }

                _config.Templates.Add(t);
                added++;
            }

            if (added > 0)
            {
                _executor.LoadConfig(_config);
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        TemplateRoots.Clear();
                        TemplateRoots.Add(TreeNodeViewModel.FromTemplateList(_config.Templates));
                        RebuildTemplateIds();
                    }
                    catch (Exception ex)
                    {
                        _appLogger.Error("UI", "Failed to update tree after template import", ex);
                    }
                });
            }

            AddLog($"? Imported {added} template(s)" +
                   (skipped > 0 ? $" ({skipped} skipped)" : "") +
                   $" from {Path.GetFileName(dlg.FileName)}", LogSeverity.Success);
        }
        catch (Exception ex)
        {
            AddLog($"? Template import failed: {ex.Message}", LogSeverity.Error);
        }
    }

    // ???????????????????????????????????????????????????????????????
    // EXPORT TEMPLATES
    // ???????????????????????????????????????????????????????????????

    /// <summary>
    /// Exports the selected Template (or all Templates) to a standalone XML file.
    /// </summary>
    [RelayCommand]
    private void ExportTemplates()
    {
        WriteBackAll();

        List<TemplateConfig> toExport;
        string defaultFileName;

        if (SelectedTemplateNode?.NodeKind == NodeKinds.Template
            && SelectedTemplateNode.ModelObject is TemplateConfig t)
        {
            toExport = [t];
            defaultFileName = $"Template_{t.ID}.xml";
        }
        else
        {
            toExport = _config.Templates.ToList();
            defaultFileName = "Templates_All.xml";
        }

        if (toExport.Count == 0)
        {
            AddLog("No templates to export.");
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "WatchList XML (*.xml)|*.xml",
            FileName = defaultFileName,
            Title = "Export Templates"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var xml = WatchListXmlParser.SerializeTemplatesToXml(toExport);
            File.WriteAllText(dlg.FileName, xml, Encoding.UTF8);
            AddLog($"? Exported {toExport.Count} template(s) ? {Path.GetFileName(dlg.FileName)}", LogSeverity.Success);
        }
        catch (Exception ex)
        {
            AddLog($"? Export failed: {ex.Message}", LogSeverity.Error);
        }
    }
}
