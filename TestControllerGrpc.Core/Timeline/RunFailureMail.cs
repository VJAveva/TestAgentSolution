using System.Net;
using System.Text;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Core.Timeline;

/// <summary>The "why did this run fail" block at the top of the result mail. Nothing is added when no step failed.</summary>
public static class RunFailureMail
{
    public const string Heading = "Why did this run fail?";

    /// <summary>The body with the summary in front: an HTML block after &lt;body&gt; for HTML mail, text lines otherwise.</summary>
    public static string Prepend(string body, bool isHtml, ExecutionSession? session, DateTime nowUtc, string? controller = null)
    {
        if (session is null || RunFailureAnalyzer.Analyze(session, DurationEstimator.Unavailable, nowUtc, controller) is not { } analysis)
            return body;
        return isHtml
            ? InsertAfterBodyTag(body, Html(analysis) + NotesHeadingHtml)
            : Text(analysis) + Environment.NewLine + NotesHeadingText + Environment.NewLine + body;
    }

    public const string NotesHeadingText = "PIPELINE NOTES (written before the run; the summary above is what happened)";
    private const string NotesHeadingHtml =
        "<div style='font-family:Segoe UI,Arial,sans-serif;font-size:12px;font-weight:600;color:#555;margin:0 0 4px 0'>Pipeline notes (written before the run; the summary above is what happened)</div>";

    /// <summary>"FAILED - ", "PASSED WITH WARNINGS - " or "PASSED - ", decided by the controller from the run so far.</summary>
    public static string SubjectPrefix(ExecutionSession? session, DateTime nowUtc)
    {
        if (session is null) return "";
        var a = RunFailureAnalyzer.Analyze(session, DurationEstimator.Unavailable, nowUtc);
        return a is null ? "PASSED - " : a.OnlyWarnings ? "PASSED WITH WARNINGS - " : "FAILED - ";
    }

    /// <summary>Puts the prefix in front once; a subject that already starts with a verdict keeps it.</summary>
    public static string PrefixSubject(string? subject, string prefix)
    {
        var s = subject ?? "";
        if (prefix.Length == 0) return s;
        foreach (var p in new[] { "FAILED - ", "PASSED WITH WARNINGS - ", "PASSED - " })
            if (s.StartsWith(p, StringComparison.OrdinalIgnoreCase)) s = s[p.Length..];
        return prefix + s;
    }

    public static string Text(RunFailureAnalysis a)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Heading.ToUpperInvariant());
        sb.AppendLine(a.Verdict);
        sb.AppendLine();
        foreach (var n in a.Nodes)
        {
            sb.AppendLine($"{n.Node,-12} {n.Result,-20} reached: {n.StageReached}");
            if (n.Reason.Length > 0) sb.AppendLine($"    Why:  {n.Reason}");
            if (n.NextAction.Length > 0) sb.AppendLine($"    Next: {n.NextAction}");
            if (n.SummaryPath is { } path) sb.AppendLine($"    Install summary: {path}");
        }
        if (NotRunLine(a) is { } notRun) sb.AppendLine(notRun);
        sb.AppendLine();
        foreach (var r in a.RootCauses)
        {
            sb.AppendLine($"Root cause: {r.Step.Label}{Facts(r.Step)}");
            foreach (var line in r.Step.ErrorLines) sb.AppendLine($"    {line}");
            if (Caused(r) is { Length: > 0 } caused) sb.AppendLine($"    {caused}");
        }
        if (a.TimeLostSeconds is > 0 and var lost) sb.AppendLine($"Time lost: the run went on for {Minutes(lost)} after the first root cause.");
        sb.AppendLine(new string('-', 60));
        return sb.ToString();
    }

    public static string Html(RunFailureAnalysis a)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        const string Cell = "padding:4px 8px;border-bottom:1px solid #e0e3e7;vertical-align:top;text-align:left";
        var sb = new StringBuilder();
        sb.Append("<div style='border:1px solid #c0392b;border-left:4px solid #c0392b;padding:8px 12px;margin:0 0 12px 0;font-family:Segoe UI,Arial,sans-serif;font-size:13px'>");
        sb.Append($"<div style='font-weight:600;color:#c0392b'>{E(Heading)}</div>");
        sb.Append($"<div style='margin:4px 0 8px 0'><b>{E(a.Verdict)}</b></div>");
        if (a.Nodes.Count > 0)
        {
            sb.Append("<table cellpadding='0' cellspacing='0' style='border-collapse:collapse;font-size:12px;margin:0 0 8px 0'>");
            sb.Append($"<tr><th style='{Cell}'>Node</th><th style='{Cell}'>Stage reached</th><th style='{Cell}'>Result</th><th style='{Cell}'>Reason</th><th style='{Cell}'>Next action</th></tr>");
            foreach (var n in a.Nodes)
            {
                var color = n.Result switch { "Failed" => "#c0392b", "Passed" => "#137333", _ => "#8a5a00" };
                var reason = E(n.Reason) + (n.SummaryPath is { } p ? $"<br/><a href='{E(new Uri(p).AbsoluteUri)}'>Install summary</a>" : "");
                sb.Append($"<tr><td style='{Cell}'>{E(n.Node)}</td><td style='{Cell}'>{E(n.StageReached)}</td>" +
                          $"<td style='{Cell};color:{color};font-weight:600'>{E(n.Result)}</td><td style='{Cell}'>{reason}</td><td style='{Cell}'>{E(n.NextAction)}</td></tr>");
            }
            sb.Append("</table>");
        }
        if (NotRunLine(a) is { } notRun) sb.Append($"<div style='margin:0 0 8px 0;color:#555'>{E(notRun)}</div>");
        foreach (var r in a.RootCauses)
        {
            sb.Append($"<div><span style='background:#c0392b;color:#fff;padding:0 4px;font-size:11px'>ROOT CAUSE</span> {E(r.Step.Label)}{E(Facts(r.Step))}</div>");
            if (r.Step.ErrorLines.Count > 0)
                sb.Append($"<pre style='margin:2px 0 4px 16px;font-family:Consolas,monospace;font-size:12px;white-space:pre-wrap'>{E(string.Join("\n", r.Step.ErrorLines))}</pre>");
            if (Caused(r) is { Length: > 0 } caused) sb.Append($"<div style='margin:0 0 6px 16px;color:#555'>{E(caused)}</div>");
        }
        if (a.TimeLostSeconds is > 0 and var lost)
            sb.Append($"<div style='color:#555'>Time lost: the run went on for {E(Minutes(lost))} after the first root cause.</div>");
        sb.Append("</div>");
        return sb.ToString();
    }

    private const int MaxNotRunListed = 10;

    private static string? NotRunLine(RunFailureAnalysis a)
    {
        if (a.NotRunSteps.Count == 0) return null;
        var listed = string.Join(", ", a.NotRunSteps.Take(MaxNotRunListed));
        var more = a.NotRunSteps.Count > MaxNotRunListed ? $" and {a.NotRunSteps.Count - MaxNotRunListed} more" : "";
        return $"{a.NotRunSteps.Count} step{(a.NotRunSteps.Count == 1 ? "" : "s")} did not run: {listed}{more}.";
    }

    private static string Facts(FailedStep s)
    {
        var parts = new List<string>();
        if (s.ExitCode is { } code) parts.Add($"exit {code}");
        if (s.DurationSeconds is { } took)
            parts.Add(s.ExpectedSeconds is { } exp ? $"took {Minutes(took)} (expected ~{Minutes(exp)})" : $"took {Minutes(took)}");
        if (s.StartedUtc is { } at) parts.Add($"started {at:HH:mm} UTC");
        return parts.Count == 0 ? "" : " - " + string.Join(", ", parts);
    }

    private static string Caused(RootCause r) => (r.FailedCount, r.NotRunCount) switch
    {
        (0, 0) => "",
        (var f, 0) => $"{f} more failure{(f == 1 ? "" : "s")} caused by this",
        (0, var n) => $"{n} step{(n == 1 ? "" : "s")} did not run because of this",
        var (f, n) => $"{f} more failure{(f == 1 ? "" : "s")} and {n} step{(n == 1 ? "" : "s")} that did not run, caused by this",
    };

    private static string Minutes(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m" : $"{t.Seconds}s";
    }

    private static string InsertAfterBodyTag(string body, string block)
    {
        var i = body.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
        var close = i < 0 ? -1 : body.IndexOf('>', i);
        return close < 0 ? block + body : body.Insert(close + 1, block);
    }
}
