using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Moq;
using TestControllerGrpc.Core.Maintenance;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels.AgentWorkspace;
using TestControllerGrpc.Views.AgentWorkspace;

namespace TestControllerGrpc.Tests.Ui;

public sealed class UpdatesPanelLayoutTests
{
    [Fact]
    public void MaintenanceView_Should_ColourTilesAndPillsByState_When_Rendered()
    {
        var (tileBg, pillBg, rebootBg, rebootEnabled, tiles) = WpfTestHost.Run(() =>
        {
            var store = new NodeUpdateStatusStore();
            store.Apply(new NodeMaintenanceEventDto
            {
                NodeId = "REBOOT1",
                Kind = MaintenanceEventKind.RebootRequired,
                Source = MaintenanceEventSource.RegistryPoll,
                Status = new WindowsUpdateStatusDto { RebootRequired = true, ScanStatus = UpdateScanStatus.Ok, PendingCount = 0 },
            });
            var agents = new Mock<IAgentGrpcDispatcher>();
            agents.Setup(d => d.RegisteredAgents).Returns(["REBOOT1"]);
            var maintenance = new Mock<IFleetMaintenanceService>();

            using var updates = new FleetUpdatesVM(agents.Object, Dispatcher.CurrentDispatcher, store,
                maintenance: maintenance.Object, startAgeTimer: false);
            using var vm = new MaintenanceVM(null, null, Dispatcher.CurrentDispatcher);
            vm.AttachUpdates(updates);

            var view = new MaintenanceView { DataContext = vm };
            view.Measure(new Size(1200, 800));
            view.Arrange(new Rect(0, 0, 1200, 800));
            view.UpdateLayout();

            var kinds = Descendants<Border>(view).Where(b => b.Tag is AgentUpdateKind).ToList();
            var tile = kinds.First(b => (AgentUpdateKind)b.Tag == AgentUpdateKind.RebootRequired && b.Parent is not DataGridCell
                                        && Descendants<TextBlock>(b).Any(t => t.Text == "Reboot required") && b.CornerRadius.TopLeft == 4);
            var pill = kinds.Last(b => (AgentUpdateKind)b.Tag == AgentUpdateKind.RebootRequired);
            var reboot = Descendants<Button>(view).Single(b => Equals(b.Content, "Reboot"));
            return (((SolidColorBrush)tile.Background).Color, ((SolidColorBrush)pill.Background).Color,
                ((SolidColorBrush)Application.Current.Resources["StatusRebootBg"]).Color, reboot.IsEnabled,
                kinds.Count(b => b.CornerRadius.TopLeft == 4));
        });

        Assert.Equal(6, tiles);
        Assert.Equal(rebootBg, tileBg);
        Assert.Equal(rebootBg, pillBg);
        Assert.True(rebootEnabled);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var d in Descendants<T>(child)) yield return d;
        }
    }
}
