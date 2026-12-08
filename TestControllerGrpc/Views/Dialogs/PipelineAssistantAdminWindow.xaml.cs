using System.Windows;
using TestControllerGrpc.ViewModels.PipelineAssistant;

namespace TestControllerGrpc.Views.Dialogs;

public partial class PipelineAssistantAdminWindow : Window
{
    public PipelineAssistantAdminWindow(PipelineAssistantAdminViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
