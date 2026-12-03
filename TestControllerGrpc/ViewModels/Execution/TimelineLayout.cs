using TestControllerGrpc.Core.Timeline;

namespace TestControllerGrpc.ViewModels.Execution;

public enum TimelineZoom { Fit, Minutes15, Hour1, Hours4 }

/// <summary>Time to pixels: x = seconds since <see cref="StartUtc"/> times <see cref="PixelsPerSecond"/>.</summary>
public sealed record TimelineScale(DateTime StartUtc, DateTime EndUtc, double PixelsPerSecond)
{
    public double X(DateTime utc) => (utc - StartUtc).TotalSeconds * PixelsPerSecond;
    public double Width => (EndUtc - StartUtc).TotalSeconds * PixelsPerSecond;
}

/// <summary>A bar's parts, all X values relative to the bar's own left edge. A zero width means the part is absent.</summary>
public sealed record BarGeometry(
    double X, double Width, double MainWidth,
    double RemainX, double RemainWidth,
    double OverX, double OverWidth,
    double RebootX, double RebootWidth)
{
    public static readonly BarGeometry None = new(0, 0, 0, 0, 0, 0, 0, 0, 0);
}

public sealed record TimelineTick(double X, string Label);

public sealed record HeaderTexts(string Elapsed, string Remaining, string Finish, string FinishNote, string Steps, string Failed);

/// <summary>Pure layout and text rules for the run timeline, so they can be tested without WPF.</summary>
public static class TimelineLayout
{
    public const double MinBarWidth = 6;
    public const double MinTickSpacing = 80;
    private static readonly int[] TickMinutes = [1, 5, 15, 30, 60, 120, 240];

    /// <summary>Run start to the later of expected finish, now (while running) and the last bar, padded 3% each side.</summary>
    public static (DateTime Start, DateTime End) RunWindow(RunTimeline model, DateTime nowUtc)
    {
        var start = model.Header.StartedUtc;
        var end = model.Header.ExpectedFinishUtc;
        if (model.Header.IsRunning && nowUtc > end) end = nowUtc;
        foreach (var b in model.Bars)
            if (b.EndUtc is { } e && e > end) end = e;
        if (end <= start) end = start.AddMinutes(1);

        var pad = TimeSpan.FromSeconds(Math.Max(30, (end - start).TotalSeconds * 0.03));
        return (start - pad, end + pad);
    }

    public static double ZoomSeconds(TimelineZoom zoom, (DateTime Start, DateTime End) window) => zoom switch
    {
        TimelineZoom.Minutes15 => 15 * 60,
        TimelineZoom.Hour1 => 60 * 60,
        TimelineZoom.Hours4 => 4 * 60 * 60,
        _ => (window.End - window.Start).TotalSeconds,
    };

    /// <summary>The viewport shows <paramref name="visibleSeconds"/>; a window longer than that scrolls.</summary>
    public static TimelineScale Scale((DateTime Start, DateTime End) window, double visibleSeconds, double viewportWidth)
    {
        var pps = Math.Max(1, viewportWidth) / Math.Max(1, visibleSeconds);
        var end = window.End;
        // A zoom wider than the run still fills the viewport.
        if ((end - window.Start).TotalSeconds < visibleSeconds) end = window.Start.AddSeconds(visibleSeconds);
        return new TimelineScale(window.Start, end, pps);
    }

    /// <summary>The smallest step that keeps labels at least <see cref="MinTickSpacing"/> px apart.</summary>
    public static int TickStepMinutes(double pixelsPerSecond)
    {
        foreach (var m in TickMinutes)
            if (m * 60 * pixelsPerSecond >= MinTickSpacing) return m;
        return TickMinutes[^1];
    }

    /// <summary>Ticks on whole steps of local time, labelled HH:mm.</summary>
    public static IReadOnlyList<TimelineTick> Ticks(TimelineScale scale, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var step = TimeSpan.FromMinutes(TickStepMinutes(scale.PixelsPerSecond));
        var localStart = TimeZoneInfo.ConvertTimeFromUtc(scale.StartUtc, zone);
        var first = new DateTime(localStart.Ticks - localStart.Ticks % step.Ticks + step.Ticks, DateTimeKind.Unspecified);

        var ticks = new List<TimelineTick>();
        for (var local = first; ; local += step)
        {
            if (zone.IsInvalidTime(local)) continue;
            var utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
            if (utc > scale.EndUtc || ticks.Count > 500) break;
            ticks.Add(new TimelineTick(scale.X(utc), local.ToString("HH:mm")));
        }
        return ticks;
    }

    /// <summary>
    /// Done/failed/waiting: one part. Running: elapsed, then the expected remainder, or the time over the estimate.
    /// Reboots add the reboot window. Skipped and not-run steps draw nothing.
    /// </summary>
    public static BarGeometry Geometry(TimelineBar bar, TimelineScale scale, DateTime nowUtc)
    {
        if (bar.Kind is StepState.Skipped or StepState.NotRun || bar.StartUtc is not { } start) return BarGeometry.None;

        var x = scale.X(start);
        double Rel(DateTime t) => Math.Max(0, scale.X(t) - x);

        double main, remainX = 0, remain = 0, overX = 0, over = 0;
        if (bar.Kind == StepState.Running)
        {
            var now = nowUtc < start ? start : nowUtc;
            if (bar.ExpectedSeconds is { } exp)
            {
                var expectedEnd = start.AddSeconds(exp);
                if (now <= expectedEnd)
                {
                    main = Rel(now);
                    remainX = main;
                    remain = Rel(expectedEnd) - main;
                }
                else
                {
                    main = Rel(expectedEnd);
                    overX = main;
                    over = Rel(now) - main;
                }
            }
            else main = Rel(now);
        }
        else main = bar.EndUtc is { } end ? Rel(end) : 0;

        main = Math.Max(MinBarWidth, main);
        if (remainX > 0 && remainX < main) remainX = main;
        if (overX > 0 && overX < main) overX = main;

        double rebootX = 0, reboot = 0;
        if (bar.IsReboot && bar.RebootSentUtc is { } sent)
        {
            var back = bar.BackOnlineUtc ?? (bar.Kind == StepState.Running ? nowUtc : bar.EndUtc ?? nowUtc);
            rebootX = Rel(sent);
            reboot = Math.Max(0, Rel(back) - rebootX);
        }

        var width = Math.Max(Math.Max(main, remainX + remain), Math.Max(overX + over, rebootX + reboot));
        return new BarGeometry(x, width, main, remainX, remain, overX, over, rebootX, reboot);
    }

    /// <summary>45s, 8m, 1h 05m.</summary>
    public static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes:00}m";
        if (t.TotalMinutes >= 1) return $"{(int)t.TotalMinutes}m";
        return $"{t.Seconds}s";
    }

    public static string Approx(double seconds) => "~" + Duration(seconds);

    /// <summary>1:12:05 or 08:14.</summary>
    public static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    /// <summary>Header KPI texts. A forecast with unestimated steps is a lower bound and says so; nothing is invented.</summary>
    public static HeaderTexts Header(RunTimeline model, DateTime nowUtc, TimeZoneInfo? zone = null)
    {
        var h = model.Header;
        var steps = $"{h.StepsDone} / {h.StepsTotal}";
        var failed = h.Failed == 0 ? "0" : h.Failed.ToString();
        if (!h.IsRunning)
        {
            var end = h.FinishedUtc ?? h.ExpectedFinishUtc;
            return new HeaderTexts(Clock((end - h.StartedUtc).TotalSeconds), "—", Local(end, zone), "finished", steps, failed);
        }

        var elapsed = Clock((nowUtc - h.StartedUtc).TotalSeconds);
        if (!model.EstimatesAvailable)
            return new HeaderTexts(elapsed, "—", "—", "estimate unavailable", steps, failed);

        var mark = h.FinishIsLowerBound ? "≥ " : "~";
        var left = (h.ExpectedFinishUtc - nowUtc).TotalSeconds;
        var remaining = left <= 0 ? "due now" : (h.FinishIsLowerBound ? "≥ " : "") + Approx(left);
        var sub = h.FinishIsLowerBound
            ? $"{h.StepsWithoutEstimate} step{(h.StepsWithoutEstimate == 1 ? "" : "s")} without estimate"
            : "expected finish";
        return new HeaderTexts(elapsed, remaining, mark + Local(h.ExpectedFinishUtc, zone), sub, steps, failed);
    }

    /// <summary>The running step's progress, e.g. "8m of ~24m · ~16m left" or "28m of ~24m · 4m over".</summary>
    public static string RunningText(TimelineBar bar, DateTime nowUtc, bool estimatesAvailable)
    {
        var elapsed = bar.StartUtc is { } s ? (nowUtc - s).TotalSeconds : 0;
        if (!estimatesAvailable) return $"{Duration(elapsed)} · estimate unavailable";
        if (bar.ExpectedSeconds is not { } exp) return $"{Duration(elapsed)} · no estimate yet";
        var left = exp - elapsed;
        return left >= 0
            ? $"{Duration(elapsed)} of {Approx(exp)} · {Approx(left)} left"
            : $"{Duration(elapsed)} of {Approx(exp)} · {Duration(-left)} over";
    }

    /// <summary>The left status column under the agent name.</summary>
    public static string RowText(TimelineRow row, TimelineBar? focus, DateTime nowUtc, bool estimatesAvailable, TimeZoneInfo? zone = null)
    {
        if (!row.InRun) return "Not in this run";
        if (focus is null) return row.State == RowState.Idle ? "Idle" : row.State.ToString();
        return row.State switch
        {
            RowState.Running => $"{focus.Step} · {RunningText(focus, nowUtc, estimatesAvailable)}",
            RowState.Waiting => focus.StartUtc is { } at
                ? $"Idle · next: {focus.Step} {(focus.ExpectedSeconds is null ? "≥ " : "~")}{Local(at, zone)}"
                : $"Idle · next: {focus.Step}",
            RowState.Failed => focus.ExitCode is { } code ? $"{focus.Step} failed (exit {code})" : $"{focus.Step} failed",
            RowState.Done => "Done",
            _ => "Idle",
        };
    }

    /// <summary>Multi-line hover text for a bar.</summary>
    public static string Tooltip(TimelineBar bar, DateTime nowUtc, bool estimatesAvailable, TimeZoneInfo? zone = null)
    {
        var lines = new List<string> { $"{bar.Step}  ({bar.Agent})", $"Group: {(string.IsNullOrEmpty(bar.GroupPath) ? "(root)" : bar.GroupPath)}" };
        switch (bar.Kind)
        {
            case StepState.Running:
                lines.Add($"Running since {Local(bar.StartUtc, zone)}");
                lines.Add(RunningText(bar, nowUtc, estimatesAvailable));
                if (bar.LastOutputUtc is { } o) lines.Add($"Last output {Duration((nowUtc - o).TotalSeconds)} ago");
                break;
            case StepState.Waiting:
                lines.Add(bar.ExpectedSeconds is null
                    ? $"Waiting · starts ≥ {Local(bar.StartUtc, zone)} · no estimate"
                    : $"Waiting · starts ~{Local(bar.StartUtc, zone)} · takes {Approx(bar.ExpectedSeconds.Value)}");
                break;
            case StepState.Done or StepState.Failed:
                var took = bar.StartUtc is { } s && bar.EndUtc is { } e ? (e - s).TotalSeconds : 0;
                lines.Add($"{(bar.Kind == StepState.Done ? "Done" : "Failed")} {Local(bar.StartUtc, zone)}–{Local(bar.EndUtc, zone)} · took {Duration(took)}");
                if (bar.ExpectedSeconds is { } exp)
                    lines.Add(took > exp ? $"Expected {Approx(exp)} · +{Duration(took - exp)} over" : $"Expected {Approx(exp)}");
                if (bar.ExitCode is { } code && bar.Kind == StepState.Failed) lines.Add($"Exit code {code}");
                if (!string.IsNullOrWhiteSpace(bar.Reason)) lines.Add(bar.Reason!);
                break;
            default:
                lines.Add(bar.Kind == StepState.Skipped ? "Skipped" : "Not run");
                break;
        }

        if (bar.Kind is StepState.Running or StepState.Waiting && estimatesAvailable && bar.ExpectedSeconds is not null)
            lines.Add($"Estimate: {SourceText(bar.EstimateSource)}, {bar.SampleCount} run(s)");
        if (bar.TimeoutSeconds > 0) lines.Add($"Timeout {Duration(bar.TimeoutSeconds)}");
        if (bar.IsReboot && bar.RebootSentUtc is { } sent)
            lines.Add(bar.BackOnlineUtc is { } back
                ? $"Reboot {Local(sent, zone)} · back online {Local(back, zone)}"
                : $"Reboot sent {Local(sent, zone)} · waiting for the agent");
        lines.Add("Click to see this agent's log");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>"+8m" for a finished step that took longer than expected, else empty.</summary>
    public static string OverBadge(TimelineBar bar)
    {
        if (bar.Kind is not (StepState.Done or StepState.Failed) || bar.ExpectedSeconds is not { } exp
            || bar.StartUtc is not { } s || bar.EndUtc is not { } e) return "";
        var over = (e - s).TotalSeconds - exp;
        return over >= 60 ? $"+{Duration(over)}" : "";
    }

    public static string SourceText(EstimateSource source) => source switch
    {
        EstimateSource.SameAgent => "this agent",
        EstimateSource.AnyAgent => "any agent",
        EstimateSource.RebootMedian => "reboot median",
        EstimateSource.Unavailable => "unavailable",
        _ => "none",
    };

    public static string Local(DateTime? utc, TimeZoneInfo? zone = null) =>
        utc is { } u ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(u, DateTimeKind.Utc), zone ?? TimeZoneInfo.Local).ToString("HH:mm") : "--:--";
}
