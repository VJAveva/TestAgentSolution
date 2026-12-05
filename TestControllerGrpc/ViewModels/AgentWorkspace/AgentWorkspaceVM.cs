using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestControllerGrpc.Core.Maintenance;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.ViewModels.AgentWorkspace;

public enum AgentWorkspaceMode { Fleet, Monitor, Registry, Maintenance }

public partial class AgentWorkspaceVM : ObservableObject, IDisposable
{
    [ObservableProperty] private AgentWorkspaceMode _currentMode = AgentWorkspaceMode.Fleet;

    public FleetVM Fleet { get; }
    public MonitorVM Monitor { get; }
    public RegistryVM Registry { get; }
    public MaintenanceVM Maintenance { get; }

    /// <summary>Windows Update banners, notifications and rollup — shared by the Fleet and Maintenance tabs.</summary>
    public FleetUpdatesVM Updates { get; }

    public AgentWorkspaceVM(
        IAgentGrpcDispatcher dispatcher,
        AgentLockManager lockManager,
        ExecutionSessionManager sessionManager,
        IEventAggregator events,
        Dispatcher uiDispatcher,
        IFleetMaintenanceService? maintenanceService = null,
        IMaintenanceStateStore? maintenanceState = null,
        IMaintenanceOperationStore? maintenanceStore = null,
        INodeUpdateStatusStore? updateStatus = null,
        IFleetNotificationService? notifications = null,
        UpdatePolicyStore? updatePolicy = null,
        INodeUpdateInstaller? updateInstaller = null,
        CapabilityChecker? capabilities = null,
        MaintenanceOptions? maintenanceOptions = null)
    {
        Fleet = new FleetVM(dispatcher, lockManager, sessionManager, events, uiDispatcher, maintenanceService, maintenanceState);
        Monitor = new MonitorVM(dispatcher, lockManager, sessionManager, events, uiDispatcher);
        Registry = new RegistryVM(dispatcher, lockManager, events, uiDispatcher);
        Maintenance = new MaintenanceVM(maintenanceService, maintenanceStore, uiDispatcher);
        Updates = new FleetUpdatesVM(dispatcher, uiDispatcher, updateStatus, notifications, maintenanceService, updatePolicy, updateInstaller, capabilities, maintenanceOptions,
            pipelineOf: node => lockManager.GetLock(node) is { } l ? (string.IsNullOrEmpty(l.WatchItemTag) ? l.SessionId : l.WatchItemTag) : null);

        Fleet.AttachUpdates(Updates);
        Maintenance.AttachUpdates(Updates);

        Fleet.AgentSelected += OnFleetAgentSelected;
        Fleet.RegisterAgentClicked += () => RegisterNew();
        Monitor.BackRequested += () => CurrentMode = AgentWorkspaceMode.Fleet;
        Updates.ReviewRequested += () => CurrentMode = AgentWorkspaceMode.Maintenance;
    }

    // The fleet health probe only feeds the Fleet cards, so it is suspended while another tab is showing.
    partial void OnCurrentModeChanged(AgentWorkspaceMode value) =>
        Fleet.SetActive(value == AgentWorkspaceMode.Fleet);

    private void OnFleetAgentSelected(string agentName)
    {
        Monitor.LoadAgent(agentName);
        CurrentMode = AgentWorkspaceMode.Monitor;
    }

    [RelayCommand]
    private void SwitchMode(string? modeName)
    {
        if (Enum.TryParse<AgentWorkspaceMode>(modeName, out var mode))
            CurrentMode = mode;
    }

    [RelayCommand]
    private void RegisterNew()
    {
        CurrentMode = AgentWorkspaceMode.Registry;
        Registry.StartAddNew();
    }

    public void Dispose()
    {
        Fleet.Dispose();
        Registry.Dispose();
        Maintenance.Dispose();
        Updates.Dispose();
    }
}
