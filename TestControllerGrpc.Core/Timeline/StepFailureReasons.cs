using System.Text.RegularExpressions;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Core.Timeline;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ReasonKind>))]
public enum ReasonKind
{
    InstalledOk,
    InstallFailed,
    InstallTimedOut,
    PrereqMissing,
    StepTimeout,
    AgentUnreachable,
    RevertFailed,
    ExitCode,
    FailLine,
    Unknown,
}

/// <summary>Why one step failed, in plain words, and what to do about it. Never the raw command line.</summary>
public sealed record PlainReason(ReasonKind Kind, string Text, string NextAction, string? SummaryPath = null)
{
    /// <summary>The step's work actually succeeded; only the watcher or the exit code disagreed.</summary>
    public bool IsWarning => Kind == ReasonKind.InstalledOk;
}

/// <summary>
/// Reason source, in order: the step's RESULT line, known patterns, the exit code's meaning, the last [FAIL] line.
/// </summary>
public static class StepFailureReasons
{
    private static readonly Regex GrpcCancelled = new(@"gRPC call cancelled after (\d+):(\d\d):(\d\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Unreachable = new(
        @"actively refused|StatusCode=""?Unavailable|unreachable|gRPC service down|No connection could be made|did not recover within",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OldScriptSetupOk = new(@"Setup\.exe (?:final )?return code:? (0|3010|1641)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Dictionary<int, string> ExitMeanings = new()
    {
        [1602] = "cancelled",
        [1603] = "fatal install error",
        [1618] = "another install was running",
        [1619] = "install package not found",
        [1641] = "succeeded, restart started",
        [3010] = "succeeded, restart needed",
    };

    public static PlainReason Explain(TimelineBar bar, IReadOnlyList<string> output, string controller)
    {
        var node = bar.Agent;
        var step = bar.Step;

        if (InstallResultLine.FindLast(output) is { } result)
            return FromResult(result, bar, controller);

        var error = bar.Reason ?? "";
        if (GrpcCancelled.Match(error) is { Success: true } cancel)
        {
            var limit = bar.TimeoutSeconds > 0
                ? bar.TimeoutSeconds
                : int.Parse(cancel.Groups[1].Value) * 3600 + int.Parse(cancel.Groups[2].Value) * 60 + int.Parse(cancel.Groups[3].Value);
            var usual = bar.ExpectedSeconds is { } e ? $" (usually {Span(e, " ")})" : "";
            return new(ReasonKind.StepTimeout,
                $"'{step}' took longer than its {Span(limit, "-")} Timeout on {node}{usual}.",
                $"Check {node} is responsive and the share it reads is reachable, or raise the step's Timeout.");
        }

        var tail = output.TakeLast(20).ToList();
        if (Unreachable.IsMatch(error) || tail.Any(Unreachable.IsMatch))
            return new(ReasonKind.AgentUnreachable,
                $"{node} could not be reached: the agent was not answering when '{step}' ran.",
                $"Check the agent is running on {node} (Fleet tab), then run the pipeline again.");

        if (step.Contains("Install", StringComparison.OrdinalIgnoreCase)
            && output.Select(l => OldScriptSetupOk.Match(l)).LastOrDefault(m => m.Success) is { } setupOk)
            return new(ReasonKind.InstalledOk,
                $"Installed OK on {node} (Setup.exe returned {setupOk.Groups[1].Value}); the install watcher gave up before it saw the end.",
                "Raise the install time limit (the number after the response folder in the install step).");

        var lastFail = output.LastOrDefault(l => l.Contains("[FAIL]", StringComparison.OrdinalIgnoreCase)) is { } f
            ? Clean(f[(f.IndexOf("[FAIL]", StringComparison.OrdinalIgnoreCase) + "[FAIL]".Length)..])
            : null;

        if (step.Contains("Revert", StringComparison.OrdinalIgnoreCase))
            return new(ReasonKind.RevertFailed,
                $"Revert of {node} failed: {lastFail ?? ExitText(bar.ExitCode) ?? "no reason in the output"}.",
                $"Check the revert log on the controller and that {node} exists in vCloud.");

        if (bar.ExitCode is { } code && ExitMeanings.TryGetValue(code, out var meaning))
            return new(ReasonKind.ExitCode,
                $"'{step}' failed on {node}: exit {code} ({meaning}){(lastFail is null ? "" : $" - {lastFail}")}.",
                code is 3010 or 1641
                    ? $"The work succeeded; restart {node}, or make the step return 0 for this code."
                    : $"Open the step output for {node}.");

        if (lastFail is not null)
            return new(ReasonKind.FailLine, $"'{step}' failed on {node}: {lastFail}.", $"Open the step output for {node}.");

        return new(ReasonKind.Unknown,
            $"'{step}' failed on {node}{(ExitText(bar.ExitCode) is { } x ? $" ({x})" : "")}.",
            $"Open the step output for {node}.");
    }

    private static PlainReason FromResult(InstallResultLine r, TimelineBar bar, string controller)
    {
        var node = bar.Agent;
        var machine = r.Machine.Length > 0 ? r.Machine : node.ToLowerInvariant();
        var why = Clean(r.Reason);
        var isPatch = bar.Step.Contains("patch", StringComparison.OrdinalIgnoreCase);
        var summary = r.Build.Length == 0 || r.Status == "PrereqMissing"
            ? null
            : $@"\\{controller}\c$\TestResults\{r.Build}\{(isPatch ? "Patch" : "Install")}\{machine}\{(isPatch ? "Patch" : "Install")}Summary_{machine}_{r.Build}.html";
        var what = isPatch ? "Patch" : "Install";

        if (r.IsSuccess)
            return new(ReasonKind.InstalledOk,
                $"{what} OK on {node}{(r.Status == "SuccessReboot" ? ", restart needed" : "")}, but the step returned exit {bar.ExitCode}.",
                $"Nothing to fix on {node}; the step's exit code is not treated as success.", summary);
        if (r.Status == "TimedOut" && r.SetupSucceeded)
            return new(ReasonKind.InstalledOk,
                $"Installed OK on {node} (Setup.exe returned {r.Setup}); the install watcher gave up: {why}.",
                "Raise the install time limit (the number after the response folder in the install step).", summary);
        if (r.Status == "InstalledSetupStillRunning")
            return new(ReasonKind.InstallTimedOut,
                $"{(isPatch ? "Patch" : "Build")} installed on {node} ({why}); the run stopped so nothing disturbs Setup.exe.",
                $"Check Setup.exe has exited on {node}, then re-run from the next step; raise the install time limit if this repeats.", summary);
        if (r.Status == "TimedOut")
            return new(ReasonKind.InstallTimedOut,
                $"{what} did not finish on {node}: {why}.",
                $"Open the install summary for {node}; the install may still be running there.", summary);
        if (r.Status == "PrereqMissing")
            return new(ReasonKind.PrereqMissing,
                $"{what} could not start on {node}: {why}.",
                $"Check the build drop and the response file are reachable from {node}.");
        return new(ReasonKind.InstallFailed,
            $"{what} failed on {node}: {why}.",
            $"Open the install summary for {node}.", summary);
    }

    private static string? ExitText(int? code) => code is { } c ? $"exit {c}" : null;

    private static string Clean(string text) => (SecurityRedactor.Redact(text.Trim().TrimEnd('.')) ?? "").Trim();

    private static string Span(double seconds, string joiner)
        => seconds < 90 ? $"{Math.Round(seconds)}{joiner}s" : $"{Math.Round(seconds / 60)}{joiner}min";
}
