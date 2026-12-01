using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using TestControllerGrpc.ViewModels;

namespace TestControllerGrpc.Views.Dialogs;

/// <summary>
/// Validate All Pipelines: every pipeline's readiness in one table. Non-modal, so the user can fix a
/// pipeline in the tree and press Re-check without closing it.
/// </summary>
public partial class ValidateAllWindow : Window
{
    private readonly ValidateAllViewModel _vm;

    public ValidateAllWindow(ValidateAllViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
    }

    /// <summary>Shows the window next to its owner (or centred when the shell is not up yet).</summary>
    public static ValidateAllWindow Open(ValidateAllViewModel vm, Window? owner)
    {
        var window = new ValidateAllWindow(vm);
        if (owner is not null && owner.IsLoaded) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.Show();
        return window;
    }

    private void Problems_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox list && list.SelectedItem is ValidateAllProblemViewModel problem)
        {
            _vm.Navigate(problem);
            e.Handled = true; // the pipeline grid behind must not navigate a second time
        }
    }

    private void Problems_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not ListBox list) return;
        _vm.Navigate(list.SelectedItem as ValidateAllProblemViewModel);
        e.Handled = true;
    }

    private void PipelineGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Each Control raises its own MouseDoubleClick, so Handled on the problem list does not stop this one.
        if (IsInsideProblemList(e.OriginalSource as DependencyObject)) return;
        _vm.Navigate(PipelineGrid.SelectedItem as ValidateAllRowViewModel);
    }

    private bool IsInsideProblemList(DependencyObject? source)
    {
        for (var d = source; d is not null && d != PipelineGrid;
             d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ListBox) return true;
        return false;
    }

    private async void Recheck_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _vm.RecheckAsync();
        }
        catch (Exception ex)
        {
            ThemedMessageBox.Show($"Could not re-run the validation: {ex.Message}", "Re-check",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_vm.ReportText);
        }
        catch (Exception ex)
        {
            // The clipboard can be locked by another process; losing a copy must not close the window.
            ThemedMessageBox.Show($"Could not copy the report: {ex.Message}", "Copy report",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Save Validate All report",
            Filter = "Markdown (*.md)|*.md|Text (*.txt)|*.txt",
            FileName = $"validate-all_{DateTime.Now:yyyyMMdd_HHmmss}.md",
        };

        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var isMarkdown = dialog.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(dialog.FileName, isMarkdown ? _vm.ToMarkdown() : _vm.ReportText);
        }
        catch (Exception ex)
        {
            ThemedMessageBox.Show($"Could not save the report: {ex.Message}", "Save report",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
