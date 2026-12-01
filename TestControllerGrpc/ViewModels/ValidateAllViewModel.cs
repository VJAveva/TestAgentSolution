using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using TestControllerGrpc.Core.Preflight;

namespace TestControllerGrpc.ViewModels;

/// <summary>The Validate All window: one row per pipeline, filterable, re-runnable, and a way back to the tree.</summary>
public sealed partial class ValidateAllViewModel : ObservableObject
{
    private readonly Func<ValidationMode, Task<ValidateAllResult>> _run;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary), nameof(FailCount), nameof(WarnCount), nameof(OkCount), nameof(AllCount),
        nameof(NotesText), nameof(ModeText))]
    private ValidateAllResult _result;

    [ObservableProperty] private string _filter = "All";
    [ObservableProperty] private bool _isFullMode;
    [ObservableProperty] private bool _isBusy;

    public ValidateAllViewModel(ValidateAllResult result, Func<ValidationMode, Task<ValidateAllResult>> run)
    {
        _run = run;
        _result = result;
        _isFullMode = result.Mode == ValidationMode.Full;
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        RowsView.Filter = o => o is ValidateAllRowViewModel row && Matches(row);
        Load(result);
    }

    public ObservableCollection<ValidateAllRowViewModel> Rows { get; } = [];
    public ICollectionView RowsView { get; }

    public string Summary => $"{Result.Summary} - {Result.Elapsed.TotalSeconds:F1}s";
    public string ModeText => Result.Mode == ValidationMode.Full ? "Full (live checks)" : "Quick (no network)";
    public string NotesText => string.Join(Environment.NewLine, Result.Notes);
    public int AllCount => Result.Pipelines.Count;
    public int FailCount => Result.Count(PipelineReadiness.Fail);
    public int WarnCount => Result.Count(PipelineReadiness.Warn);
    public int OkCount => Result.Count(PipelineReadiness.Ok);

    public string ReportText => Result.ToPlainText();
    public string ToMarkdown() => Result.ToMarkdown();

    /// <summary>(pipeline tag, step or node path) - the host selects that node in the WatchList tree.</summary>
    public event Action<string, string?>? NavigateRequested;

    public void Navigate(ValidateAllProblemViewModel? problem)
    {
        if (problem is null) return;
        NavigateRequested?.Invoke(problem.PipelineTag, problem.FirstStep);
    }

    public void Navigate(ValidateAllRowViewModel? row)
    {
        if (row is null) return;
        NavigateRequested?.Invoke(row.Tag, null);
    }

    public async Task RecheckAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var result = await _run(IsFullMode ? ValidationMode.Full : ValidationMode.Quick);
            Update(result);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Shows a newer result, keeping the filter.</summary>
    public void Update(ValidateAllResult result)
    {
        Result = result;
        Load(result);
    }

    partial void OnFilterChanged(string value) => RowsView.Refresh();

    private bool Matches(ValidateAllRowViewModel row) => Filter switch
    {
        "Fail" => row.Readiness == PipelineReadiness.Fail,
        "Warn" => row.Readiness == PipelineReadiness.Warn,
        "OK" => row.Readiness == PipelineReadiness.Ok,
        _ => true,
    };

    private void Load(ValidateAllResult result)
    {
        Rows.Clear();
        foreach (var p in result.Pipelines) Rows.Add(new ValidateAllRowViewModel(p));
    }

    /// <summary>
    /// The tree node name a step refers to: a step name as-is, or the last Action/Group/Ref/Initialize
    /// segment of a structure node path ("WatchItem[P].Event[Renamed].Group[g].Action[a]" -> "a").
    /// Null when the path names only the pipeline or event.
    /// </summary>
    public static string? StepTarget(string? step)
    {
        if (string.IsNullOrWhiteSpace(step)) return null;
        if (!step.Contains('[')) return step.Trim();

        var segments = NodeSegment().Matches(step);
        for (var i = segments.Count - 1; i >= 0; i--)
        {
            var kind = segments[i].Groups["kind"].Value;
            if (kind is "Action" or "Group" or "ActionGroup" or "Ref" or "Initialize")
                return segments[i].Groups["name"].Value;
        }
        return null;
    }

    [GeneratedRegex(@"(?<kind>[A-Za-z]+)\[(?<name>[^\]]*)\]")]
    private static partial Regex NodeSegment();
}

public sealed class ValidateAllRowViewModel
{
    public ValidateAllRowViewModel(PipelineValidation p)
    {
        Tag = p.Tag;
        Readiness = p.Status;
        ParameterSource = p.ParameterSource;
        ProblemSummary = p.ProblemSummary;
        BuildNote = p.BuildNote;
        Problems = p.Problems
            .OrderBy(x => x.Severity switch { PreflightStatus.Fail => 0, PreflightStatus.Warn => 1, _ => 2 })
            .Select(x => new ValidateAllProblemViewModel(p.Tag, x))
            .ToList();
        Tokens = p.Tokens;
    }

    public string Tag { get; }
    public PipelineReadiness Readiness { get; }
    public string ParameterSource { get; }
    public string ProblemSummary { get; }
    public string BuildNote { get; }
    public IReadOnlyList<ValidateAllProblemViewModel> Problems { get; }
    public IReadOnlyList<PipelineTokenUse> Tokens { get; }
    public bool HasTokens => Tokens.Count > 0;

    /// <summary>Mapped so the pre-flight status brushes can be reused.</summary>
    public PreflightStatus Status => Readiness switch
    {
        PipelineReadiness.Fail => PreflightStatus.Fail,
        PipelineReadiness.Warn => PreflightStatus.Warn,
        _ => PreflightStatus.Pass,
    };

    public string StatusText => Readiness switch
    {
        PipelineReadiness.Fail => "FAIL",
        PipelineReadiness.Warn => "WARN",
        _ => "OK",
    };

    /// <summary>Sort key so FAIL rows come first when the STATUS column is sorted.</summary>
    public int SortKey => Readiness switch { PipelineReadiness.Fail => 0, PipelineReadiness.Warn => 1, _ => 2 };
}

public sealed class ValidateAllProblemViewModel
{
    public ValidateAllProblemViewModel(string pipelineTag, PipelineProblem problem)
    {
        PipelineTag = pipelineTag;
        Status = problem.Severity;
        Message = problem.Message;
        FixHint = problem.FixHint ?? "";
        StepsText = problem.Steps.Count == 0 ? "" : "Steps: " + string.Join(", ", problem.Steps);
        FirstStep = problem.Steps.Count > 0 ? problem.Steps[0] : null;
    }

    public string PipelineTag { get; }
    public PreflightStatus Status { get; }
    public string Message { get; }
    public string FixHint { get; }
    public string StepsText { get; }
    public string? FirstStep { get; }

    public string StatusText => Status switch
    {
        PreflightStatus.Fail => "FAIL",
        PreflightStatus.Warn => "WARN",
        PreflightStatus.Info => "INFO",
        _ => "OK",
    };

    /// <summary>The screen reader line for the list item.</summary>
    public override string ToString() => $"{StatusText}: {Message}";
}
