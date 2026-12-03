using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestControllerGrpc.Core.Timeline;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.ViewModels.Execution;

/// <summary>
/// The dashboard's Timeline tab: one run per view, picked from the last 20. The model is reloaded
/// (throttled) on progress events; a 1 s tick only moves the now line, running bars and header texts.
/// </summary>
public sealed partial class RunTimelineVM : ObservableObject, IDisposable
{
    private static readonly TimeSpan ReloadThrottle = TimeSpan.FromMilliseconds(250);

    private readonly RunTimelineService _service;
    private readonly Func<IEnumerable<string>>? _registeredAgents;
    private readonly TimeProvider _clock;
    private readonly TimeZoneInfo _zone;
    private readonly Dispatcher _dispatcher;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly DispatcherTimer? _tickTimer;
    private readonly DispatcherTimer? _reloadTimer;
    private bool _userPicked;
    private bool _refillingRuns;
    private bool _listDirty;
    private TimelineScale? _scale;
    private int _reloadVersion;
    private bool _disposed;

    public RunTimelineVM(
        RunTimelineService service,
        IEventAggregator? events,
        Dispatcher dispatcher,
        Func<IEnumerable<string>>? registeredAgents = null,
        TimeProvider? clock = null,
        TimeZoneInfo? zone = null,
        bool startTimers = true)
    {
        _service = service;
        _dispatcher = dispatcher;
        _registeredAgents = registeredAgents;
        _clock = clock ?? TimeProvider.System;
        _zone = zone ?? TimeZoneInfo.Local;

        if (events is not null)
        {
            _subscriptions.Add(events.Subscribe<NodeProgressEvent>(e => OnRunChanged(e.SessionId, listChanged: false)));
            _subscriptions.Add(events.Subscribe<ExecutionStartedEvent>(e => OnRunChanged(e.SessionId, listChanged: true)));
            _subscriptions.Add(events.Subscribe<ExecutionCompletedEvent>(e => OnRunChanged(e.SessionId, listChanged: true)));
        }

        if (startTimers)
        {
            _tickTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Tick(), dispatcher);
            _reloadTimer = new DispatcherTimer(ReloadThrottle, DispatcherPriority.Background, async (_, _) =>
            {
                _reloadTimer!.Stop();
                await ReloadAsync();
            }, dispatcher);
            _reloadTimer.Stop();
            _tickTimer.Start();
        }
    }

    // ── Picker ────────────────────────────────────────────────────────

    public ObservableCollection<RunChoice> Runs { get; } = [];

    [ObservableProperty] private RunChoice? _selectedRun;

    partial void OnSelectedRunChanged(RunChoice? value)
    {
        if (_refillingRuns) return;
        // The user picked it, so a new run starting does not take the view away.
        _userPicked = value is not null;
        _ = ReloadAsync();
    }

    [ObservableProperty] private bool _hasRun;
    [ObservableProperty] private string _emptyText = "No runs yet. Start a pipeline to see its timeline.";

    // ── Header ────────────────────────────────────────────────────────

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _metaText = "";
    [ObservableProperty] private string _elapsedText = "";
    [ObservableProperty] private string _remainingText = "";
    [ObservableProperty] private string _finishText = "";
    [ObservableProperty] private string _finishNote = "";
    [ObservableProperty] private string _stepsText = "";
    [ObservableProperty] private string _failedText = "";
    [ObservableProperty] private bool _hasFailed;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private GridLength _splitDone = new(0, GridUnitType.Star);
    [ObservableProperty] private GridLength _splitFailed = new(0, GridUnitType.Star);
    [ObservableProperty] private GridLength _splitRunning = new(0, GridUnitType.Star);
    [ObservableProperty] private GridLength _splitWaiting = new(1, GridUnitType.Star);

    // ── Toolbar ───────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsZoomFit), nameof(IsZoom15), nameof(IsZoom1h), nameof(IsZoom4h))]
    private TimelineZoom _zoom = TimelineZoom.Fit;

    public bool IsZoomFit { get => Zoom == TimelineZoom.Fit; set { if (value) Zoom = TimelineZoom.Fit; } }
    public bool IsZoom15 { get => Zoom == TimelineZoom.Minutes15; set { if (value) Zoom = TimelineZoom.Minutes15; } }
    public bool IsZoom1h { get => Zoom == TimelineZoom.Hour1; set { if (value) Zoom = TimelineZoom.Hour1; } }
    public bool IsZoom4h { get => Zoom == TimelineZoom.Hours4; set { if (value) Zoom = TimelineZoom.Hours4; } }

    partial void OnZoomChanged(TimelineZoom value) => Layout();

    private static readonly TimelineZoom[] ZoomOrder = [TimelineZoom.Minutes15, TimelineZoom.Hour1, TimelineZoom.Hours4, TimelineZoom.Fit];

    /// <summary>Ctrl+wheel: negative zooms in (shorter span), positive zooms out; stops at the ends.</summary>
    public void StepZoom(int direction)
    {
        var i = Array.IndexOf(ZoomOrder, Zoom) + Math.Sign(direction);
        Zoom = ZoomOrder[Math.Clamp(i, 0, ZoomOrder.Length - 1)];
    }

    [ObservableProperty] private bool _followNow = true;
    partial void OnFollowNowChanged(bool value) { if (value) RequestScrollToNow(); }

    [ObservableProperty] private bool _onlyAgentsInRun = true;
    partial void OnOnlyAgentsInRunChanged(bool value) => _ = ReloadAsync();

    /// <summary>Width of the bar area, set by the view.</summary>
    [ObservableProperty] private double _viewportWidth = 800;
    partial void OnViewportWidthChanged(double value) => Layout();

    // ── Chart ─────────────────────────────────────────────────────────

    public RunTimeline? Model { get; private set; }
    public ObservableCollection<TimelineTick> Ticks { get; } = [];
    public ObservableCollection<TimelineRowVM> Rows { get; } = [];
    public ObservableCollection<RunningNowVM> RunningNow { get; } = [];

    [ObservableProperty] private double _contentWidth;
    [ObservableProperty] private bool _showNow;
    [ObservableProperty] private Thickness _nowMargin;
    [ObservableProperty] private string _nowLabel = "";
    [ObservableProperty] private bool _hasRunningNow;

    /// <summary>Asks the view to bring an X position into view (follow now).</summary>
    public event Action<double>? ScrollRequested;

    /// <summary>A bar was clicked or activated with the keyboard.</summary>
    public event Action<TimelineBarVM>? BarActivated;

    [RelayCommand]
    private void ActivateBar(TimelineBarVM? bar)
    {
        if (bar is not null) BarActivated?.Invoke(bar);
    }

    [RelayCommand]
    private Task Refresh()
    {
        _listDirty = true;
        return ReloadAsync();
    }

    // ── Loading ───────────────────────────────────────────────────────

    private void OnRunChanged(string sessionId, bool listChanged)
    {
        if (_disposed) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (listChanged) _listDirty = true;
            if (!listChanged && SelectedRun?.SessionId != sessionId) return;
            if (_reloadTimer is null) _ = ReloadAsync();
            else if (!_reloadTimer.IsEnabled) _reloadTimer.Start();
        });
    }

    /// <summary>Refreshes the picker when needed, then rebuilds the selected run. Safe to call repeatedly.</summary>
    public async Task ReloadAsync()
    {
        if (_disposed) return;
        var version = ++_reloadVersion;

        if (_listDirty || Runs.Count == 0) RefreshRunList();

        var id = SelectedRun?.SessionId;
        RunTimeline? model = null;
        if (id is not null)
        {
            var others = OnlyAgentsInRun ? null : _registeredAgents?.Invoke();
            model = await _service.GetAsync(id, others, CancellationToken.None);
        }

        // A newer reload started while this one awaited: let it win.
        if (version != _reloadVersion || _disposed) return;
        Model = model;
        HasRun = model is not null;
        Layout();
    }

    private void RefreshRunList()
    {
        _listDirty = false;
        var runs = _service.ListRuns();
        var current = SelectedRun?.SessionId;

        _refillingRuns = true;
        try
        {
            Runs.Clear();
            foreach (var r in runs) Runs.Add(new RunChoice(r, ChoiceText(r)));

            // Default: the newest running run, else the newest finished one. A run the user picked stays picked.
            var keep = Runs.FirstOrDefault(r => r.SessionId == current);
            SelectedRun = _userPicked && keep is not null ? keep
                : Runs.FirstOrDefault(r => r.Summary.IsRunning) ?? keep ?? Runs.FirstOrDefault();
        }
        finally { _refillingRuns = false; }
    }

    private string ChoiceText(TimelineRunSummary r) =>
        $"{(r.IsRunning ? "● " : "")}{r.Pipeline} · {TimelineLayout.Local(r.StartedUtc, _zone)} · {r.Status}";

    // ── Layout and ticking ────────────────────────────────────────────

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /// <summary>Full layout: window, scale, ticks, rows and bars.</summary>
    public void Layout()
    {
        var now = Now;
        Rows.Clear();
        RunningNow.Clear();
        Ticks.Clear();
        if (Model is not { } model)
        {
            _scale = null;
            ShowNow = false;
            HasRunningNow = false;
            ContentWidth = 0;
            Title = "";
            return;
        }

        var h = model.Header;
        Title = h.Pipeline;
        StatusText = h.Status;
        IsRunning = h.IsRunning;
        MetaText = string.Join(" · ", new[] { h.Build, $"started {TimelineLayout.Local(h.StartedUtc, _zone)}", $"session {h.SessionId}" }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        SplitDone = Star(h.Split.Done);
        SplitFailed = Star(h.Split.Failed);
        SplitRunning = Star(h.Split.Running);
        SplitWaiting = Star(h.Split.Waiting);

        var window = TimelineLayout.RunWindow(model, now);
        _scale = TimelineLayout.Scale(window, TimelineLayout.ZoomSeconds(Zoom, window), ViewportWidth);
        ContentWidth = _scale.Width;
        foreach (var t in TimelineLayout.Ticks(_scale, _zone)) Ticks.Add(t);

        var byAgent = model.Bars.Where(b => b.Kind is not (StepState.Skipped or StepState.NotRun))
            .GroupBy(b => b.Agent, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var row in model.Rows)
        {
            var vm = new TimelineRowVM(row);
            foreach (var bar in byAgent.GetValueOrDefault(row.Agent) ?? [])
                vm.Bars.Add(new TimelineBarVM(bar, h.SessionId));
            Rows.Add(vm);
        }

        foreach (var bar in model.Bars.Where(b => b.Kind == StepState.Running).OrderBy(b => b.StartUtc))
            RunningNow.Add(new RunningNowVM(bar));
        HasRunningNow = RunningNow.Count > 0;

        Update(now, all: true);
        if (FollowNow) RequestScrollToNow();
    }

    /// <summary>Per-second update: no new elements, only positions and texts of what moves.</summary>
    public void Tick()
    {
        if (_disposed || Model is not { } model || _scale is null || !model.Header.IsRunning) return;

        var now = Now;
        // Once now passes the end of the drawn area the layout has to grow.
        if (now > _scale.EndUtc) { Layout(); return; }

        Update(now, all: false);
        if (FollowNow) RequestScrollToNow();
    }

    private void Update(DateTime now, bool all)
    {
        if (Model is not { } model || _scale is not { } scale) return;

        var texts = TimelineLayout.Header(model, now, _zone);
        ElapsedText = texts.Elapsed;
        RemainingText = texts.Remaining;
        FinishText = texts.Finish;
        FinishNote = texts.FinishNote;
        StepsText = texts.Steps;
        FailedText = texts.Failed;
        HasFailed = model.Header.Failed > 0;
        ProgressText = $"{model.Header.ProgressPercent:0}%";

        var bars = model.Bars.ToDictionary(b => b.Id);
        foreach (var row in Rows)
        {
            foreach (var bar in row.Bars)
                if (all || bar.Bar.Kind == StepState.Running)
                    bar.Apply(TimelineLayout.Geometry(bar.Bar, scale, now), TimelineLayout.Tooltip(bar.Bar, now, model.EstimatesAvailable, _zone));

            var focus = row.Row.FocusBarId is { } id ? bars.GetValueOrDefault(id) : null;
            row.StatusText = TimelineLayout.RowText(row.Row, focus, now, model.EstimatesAvailable, _zone);
        }

        foreach (var r in RunningNow) r.Update(now, model.EstimatesAvailable, _zone);

        ShowNow = model.Header.IsRunning;
        NowMargin = new Thickness(scale.X(now), 0, 0, 0);
        NowLabel = "now " + TimelineLayout.Local(now, _zone);
    }

    private void RequestScrollToNow()
    {
        if (_scale is { } s && Model?.Header.IsRunning == true) ScrollRequested?.Invoke(s.X(Now));
    }

    private static GridLength Star(double share) => new(Math.Max(0, share), GridUnitType.Star);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tickTimer?.Stop();
        _reloadTimer?.Stop();
        foreach (var s in _subscriptions) s.Dispose();
        _subscriptions.Clear();
    }
}

/// <summary>A picker entry.</summary>
public sealed record RunChoice(TimelineRunSummary Summary, string Text)
{
    public string SessionId => Summary.SessionId;
    public override string ToString() => Text;
}

/// <summary>One agent row: the left status column and its bars.</summary>
public sealed partial class TimelineRowVM(TimelineRow row) : ObservableObject
{
    /// <summary>Shared by the agent column and the bar area so the two stay aligned.</summary>
    public const double RowHeight = 34;

    public TimelineRow Row { get; } = row;
    public string Agent => Row.Agent;
    public string State => Row.InRun ? Row.State.ToString() : "NotInRun";
    public ObservableCollection<TimelineBarVM> Bars { get; } = [];

    [ObservableProperty] private string _statusText = "";
}

/// <summary>One step's bar. Part positions are relative to the bar's left edge; see <see cref="BarGeometry"/>.</summary>
public sealed partial class TimelineBarVM(TimelineBar bar, string sessionId) : ObservableObject
{
    /// <summary>Bars narrower than this show no text inside; the tooltip still has it.</summary>
    public const double LabelMinWidth = 70;

    public TimelineBar Bar { get; } = bar;
    public string SessionId { get; } = sessionId;
    public string Kind => Bar.Kind.ToString();
    public bool IsReboot => Bar.IsReboot;
    public string OverBadge { get; } = TimelineLayout.OverBadge(bar);
    public bool HasOverBadge => OverBadge.Length > 0;

    public string AccessibleName => $"{Bar.Step} on {Bar.Agent}, {Bar.Kind switch
    {
        StepState.Done => "done",
        StepState.Failed => "failed",
        StepState.Running => "running",
        _ => "waiting",
    }}";

    [ObservableProperty] private double _x;
    [ObservableProperty] private double _width;
    [ObservableProperty] private double _mainWidth;
    [ObservableProperty] private double _remainX;
    [ObservableProperty] private double _remainWidth;
    [ObservableProperty] private double _overX;
    [ObservableProperty] private double _overWidth;
    [ObservableProperty] private double _rebootX;
    [ObservableProperty] private double _rebootWidth;
    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _tooltip = "";

    public void Apply(BarGeometry g, string tooltip)
    {
        X = g.X;
        Width = g.Width;
        MainWidth = g.MainWidth;
        RemainX = g.RemainX;
        RemainWidth = g.RemainWidth;
        OverX = g.OverX;
        OverWidth = g.OverWidth;
        RebootX = g.RebootX;
        RebootWidth = g.RebootWidth;
        Label = g.Width >= LabelMinWidth ? Bar.Step : "";
        Tooltip = tooltip;
    }
}

/// <summary>A row of the "Running now" table under the chart.</summary>
public sealed partial class RunningNowVM(TimelineBar bar) : ObservableObject
{
    public TimelineBar Bar { get; } = bar;
    public string Agent => Bar.Agent;
    public string Step => Bar.Step;

    [ObservableProperty] private string _started = "";
    [ObservableProperty] private string _elapsed = "";
    [ObservableProperty] private string _expected = "";
    [ObservableProperty] private string _remaining = "";
    [ObservableProperty] private string _finish = "";
    [ObservableProperty] private double _percent;

    public void Update(DateTime nowUtc, bool estimatesAvailable, TimeZoneInfo zone)
    {
        var start = Bar.StartUtc ?? nowUtc;
        var elapsed = (nowUtc - start).TotalSeconds;
        Started = TimelineLayout.Local(start, zone);
        Elapsed = TimelineLayout.Duration(elapsed);

        if (!estimatesAvailable || Bar.ExpectedSeconds is not { } exp)
        {
            Expected = estimatesAvailable ? "no estimate" : "unavailable";
            Remaining = "—";
            Finish = "—";
            Percent = 0;
            return;
        }

        Expected = $"{TimelineLayout.Approx(exp)} ({Bar.SampleCount} run{(Bar.SampleCount == 1 ? "" : "s")})";
        var left = exp - elapsed;
        Remaining = left >= 0 ? TimelineLayout.Approx(left) : $"{TimelineLayout.Duration(-left)} over";
        Finish = "~" + TimelineLayout.Local(start.AddSeconds(exp), zone);
        Percent = Math.Min(100, Math.Max(0, 100 * elapsed / Math.Max(1, exp)));
    }
}
