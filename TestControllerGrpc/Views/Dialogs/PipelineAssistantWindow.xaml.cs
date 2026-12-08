using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using TestControllerGrpc.Core.PipelineAssistant;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels;
using TestControllerGrpc.ViewModels.PipelineAssistant;

namespace TestControllerGrpc.Views.Dialogs;

/// <summary>Describe a pipeline in one sentence; Accept adds it to the WatchList, which then reloads and is re-validated.</summary>
public partial class PipelineAssistantWindow : Window
{
    public PipelineAssistantWindow() : this(new PipelineAssistantViewModel(
        App.Services.GetRequiredService<PipelineAssistantService>(),
        App.Services.GetRequiredService<CapabilityChecker>(),
        App.Services.GetRequiredService<CurrentUserHolder>(),
        App.Services.GetRequiredService<MainViewModel>().RevalidateAfterNextReload))
    {
    }

    public PipelineAssistantWindow(PipelineAssistantViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        Loaded += (_, _) => RequestBox.Focus();
    }

    private void OnEdit(object sender, RoutedEventArgs e) => RequestBox.Focus();

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
