using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

/// <summary>
/// Restored runs used to show the controller restart as their start time, which also let an old run's
/// values outrank parameter-file edits made after it.
/// </summary>
public class SessionRestoreTimesTests
{
    [Fact]
    public void RestoreFromDisk_Should_KeepTheRunsStartAndEndTimes_When_TheControllerRestarts()
    {
        var file = Path.Combine(Path.GetTempPath(), $"sessions-{Guid.NewGuid():N}.json");
        try
        {
            var first = new ExecutionSessionManager(new EventAggregator(), file);
            var session = first.BeginSession("Rel", "Renamed", new() { ["_BuildNumber"] = "B7" }, []);
            first.CompleteSession(session.SessionId);
            var started = session.StartedUtc;
            var completed = session.CompletedUtc!.Value;

            Thread.Sleep(50);
            var restored = new ExecutionSessionManager(new EventAggregator(), file).GetLastSession("Rel");

            Assert.NotNull(restored);
            Assert.Equal(started, restored!.StartedUtc);
            Assert.Equal(completed, restored.CompletedUtc);
            Assert.Equal(DateTimeKind.Utc, restored.StartedUtc.Kind);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
