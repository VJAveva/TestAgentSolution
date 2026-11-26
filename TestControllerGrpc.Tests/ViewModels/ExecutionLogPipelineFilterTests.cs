using System.Reflection;
using System.Runtime.CompilerServices;
using Moq;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels;

namespace TestControllerGrpc.Tests.ViewModels;

public class ExecutionLogPipelineFilterTests
{
    [Fact]
    public void PipelineFilter_Should_IncludeExecutorOutputAndLifecycle_When_SessionsAreInterleaved()
    {
        var sessions = new ExecutionSessionManager();
        sessions.BeginSession("First", "Changed", [], [], "session1");
        sessions.BeginSession("Second", "Changed", [], [], "session2");
        var locks = new AgentLockManager();
        Assert.True(locks.TryLockAgents(["agent1"], "session1", "First", "user", "WPF").Success);
        Assert.True(locks.TryLockAgents(["agent2"], "session2", "Second", "user", "WPF").Success);
        var entries = new RangeObservableCollection<LogEntryViewModel>();
        var filtered = new RangeObservableCollection<LogEntryViewModel>();
        using var buffer = new LogBufferService(entries, filtered);
        var viewModel = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        SetField(viewModel, "_sessionManager", sessions);
        SetField(viewModel, "_lockManager", locks);
        SetField(viewModel, "_appLogger", Mock.Of<IAppLogger>());
        SetField(viewModel, "_events", Mock.Of<IEventAggregator>());
        SetField(viewModel, "_logBuffer", buffer);

        Invoke(viewModel, "OnLogEntry", new PipelineLogEntry(DateTime.Now, "Event", "event started", SessionId: "session1"));
        Invoke(viewModel, "OnLogEntry", new PipelineLogEntry(DateTime.Now, "Action", "action started", Pipeline: "First"));
        Invoke(viewModel, "OnOutputReceived", "agent1", "output from first", "stdout");
        Invoke(viewModel, "OnOutputReceived", "agent2", "output from second mentions First", "stdout");
        Invoke(viewModel, "AddLog", "[session1] Event completed", LogSeverity.Success, "", "", "");
        Flush(buffer);

        var predicate = typeof(MainViewModel).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name == "PassesFilter");
        buffer.SetFilter(entry => (bool)predicate.Invoke(null,
            [entry, true, false, false, false, false, false, false, null, "First", "", "", "", "All"])!);
        buffer.ReapplyFilter();
        Assert.Equal(4, filtered.Count);
        Assert.DoesNotContain(filtered, entry => entry.AgentName == "agent2");
        Assert.Contains(filtered, entry => entry.Message.Contains("event started") && entry.SessionId == "session1");
        Assert.Contains(filtered, entry => entry.Message.Contains("action started"));
        Assert.Contains(filtered, entry => entry.Message.Contains("output from first") && entry.AgentName == "agent1");
        Assert.Contains(filtered, entry => entry.Message.Contains("Event completed"));

        Invoke(viewModel, "OnOutputReceived", "agent1", "live output", "stderr");
        Flush(buffer);
        Assert.Equal(5, filtered.Count);
        Assert.Equal(LogSeverity.Error, filtered.Last().Severity);
    }

    private static void SetField(object instance, string name, object value) =>
        typeof(MainViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    private static void Invoke(object instance, string name, params object?[] arguments) =>
        typeof(MainViewModel).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instance, arguments);

    private static void Flush(LogBufferService buffer) =>
        typeof(LogBufferService).GetMethod("OnFlush", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(buffer, [null, EventArgs.Empty]);
}