using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

/// <summary>
/// Copy-DependentBinaries on warmbak exited 2 after printing "[FAIL] VS2022 vstest.console.exe not found", and the
/// action was reported as "[FILE NOT FOUND] The command or script path may be incorrect" - a guess about exit code 2
/// that contradicted the script's own explanation. When the script says why it failed, say only that.
/// </summary>
public sealed class ExitCodeGuessTests
{
    private const string Fail = "[FAIL] VS2022 vstest.console.exe not found";

    [Fact]
    public void DescribeFailure_Should_ShowTheScriptsReasonWithoutAGuess_When_StdoutHasFailLines()
    {
        var msg = RemoteCommandStreamRunner.DescribeFailure(2, [Fail], []);

        Assert.Contains(Fail, msg);
        Assert.Contains("exit code 2", msg);
        Assert.DoesNotContain("File not found", msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RemoteFailure_Should_NotPrefixAnExitCodeMeaning_When_StdoutHasFailLines()
    {
        var agentMessage = RemoteCommandStreamRunner.DescribeFailure(2, [Fail], []);

        var msg = AgentGrpcDispatcher.ExplainRemoteFailure(2, "cmd", agentMessage, [Fail]);

        Assert.DoesNotContain("FILE NOT FOUND", msg, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("path may be incorrect", msg);
        Assert.Contains(Fail, msg);
    }

    [Fact]
    public void DescribeFailure_Should_KeepTheExitCodeMeaning_When_TheScriptPrintedNoReason()
    {
        Assert.Contains("Exit code 2 (File not found)", RemoteCommandStreamRunner.DescribeFailure(2, [], []));
    }

    [Fact]
    public void RemoteFailure_Should_KeepTheExitCodeMeaning_When_TheScriptPrintedNoReason()
    {
        var msg = AgentGrpcDispatcher.ExplainRemoteFailure(2, "cmd", "Exit code 2 (File not found).", []);

        Assert.StartsWith("[FILE NOT FOUND]", msg);
    }
}
