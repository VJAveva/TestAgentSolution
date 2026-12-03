using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels.Execution;

namespace TestControllerGrpc.Tests.Services;

/// <summary>The run header must match the step results: Failed / Completed with failures / Succeeded.</summary>
public sealed class RunStatusTests
{
    private static ExecutionSession Session(params ActionOutcome[] outcomes)
    {
        var session = new ExecutionSession { SessionId = "s1", WatchItemTag = "P" };
        foreach (var o in outcomes) session.AddResult(new ActionExecutionResult { ActionTag = o.ToString(), Outcome = o });
        return session;
    }

    [Fact]
    public void FinalState_Should_BeCompleted_When_NoStepFailed()
        => Assert.Equal(SessionState.Completed, ExecutionSessionManager.FinalState(Session(ActionOutcome.Success, ActionOutcome.Skipped)));

    [Fact]
    public void FinalState_Should_BePartialFailure_When_EveryFailureWasTolerated()
        => Assert.Equal(SessionState.PartialFailure, ExecutionSessionManager.FinalState(Session(ActionOutcome.Success, ActionOutcome.Failed)));

    [Fact]
    public void FinalState_Should_BeFailed_When_AFailureStoppedTheRun()
    {
        var session = Session(ActionOutcome.Success, ActionOutcome.Success, ActionOutcome.Failed);
        session.MarkStoppedByFailure();

        Assert.Equal(SessionState.Failed, ExecutionSessionManager.FinalState(session));
    }

    [Fact]
    public void FinalState_Should_BeFailed_When_AFatalErrorEndedTheRunBeforeAnyStep()
    {
        var session = Session();
        session.MarkStoppedByFailure();

        Assert.Equal(SessionState.Failed, ExecutionSessionManager.FinalState(session));
    }

    [Theory]
    [InlineData(SessionState.Completed, false, "Success")]
    [InlineData(SessionState.PartialFailure, false, "PartialFailure")]
    [InlineData(SessionState.Failed, false, "Failed")]
    [InlineData(SessionState.Completed, true, "Failed")]
    public void CompletedEvent_Should_CarryTheRunsOwnState_When_ARunFinishes(SessionState state, bool failedAnyway, string expected)
    {
        var session = Session(ActionOutcome.Success);
        session.State = state;

        Assert.Equal(expected, RunStatus.CompletedEvent(session, "s1", "P", failedAnyway).State);
    }

    [Theory]
    [InlineData("Success", "Succeeded")]
    [InlineData("PartialFailure", "Completed with failures")]
    [InlineData("Failed", "Failed")]
    public void StatusBadge_Should_NameTheOutcome_When_TheCardIsFinished(string status, string badge)
        => Assert.Equal(badge, new SessionCardVM { Status = status }.StatusBadge);

    [Theory]
    [InlineData(SessionState.Completed, "Succeeded")]
    [InlineData(SessionState.PartialFailure, "Completed with failures")]
    [InlineData(SessionState.Failed, "Failed")]
    public void Display_Should_UseTheSameWordsEverywhere_When_AStateIsShown(SessionState state, string text)
        => Assert.Equal(text, RunStatus.Display(state));
}
