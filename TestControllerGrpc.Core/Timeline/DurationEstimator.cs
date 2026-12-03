namespace TestControllerGrpc.Core.Timeline;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<EstimateSource>))]
public enum EstimateSource
{
    /// <summary>Median of this step on this agent.</summary>
    SameAgent,
    /// <summary>No history on this agent; median of the same step on any agent.</summary>
    AnyAgent,
    /// <summary>A reboot step with no step history; median reboot time of the agent.</summary>
    RebootMedian,
    /// <summary>History exists but holds nothing for this step: show elapsed only.</summary>
    None,
    /// <summary>This host keeps no history (standalone web): "estimate unavailable".</summary>
    Unavailable,
}

public sealed record DurationEstimate(double? ExpectedSeconds, int SampleCount, EstimateSource Source)
{
    public static DurationEstimate NoEstimate { get; } = new(null, 0, EstimateSource.None);
    public static DurationEstimate Unavailable { get; } = new(null, 0, EstimateSource.Unavailable);
    public bool HasValue => ExpectedSeconds is not null;
}

/// <summary>Same identity as <see cref="ActionDurationSample"/>: pipeline is implied by the estimator.</summary>
public sealed record StepKey(string GroupPath, string Tag, int Occurrence, string Agent);

/// <summary>Expected durations for one pipeline: median of the newest <see cref="MedianOf"/> successful runs.</summary>
public sealed class DurationEstimator
{
    public const int MedianOf = 5;

    private readonly IReadOnlyList<ActionDurationSample> _samples;
    private readonly bool _available;

    public DurationEstimator(IReadOnlyList<ActionDurationSample> samples) : this(samples, available: true) { }

    private DurationEstimator(IReadOnlyList<ActionDurationSample> samples, bool available)
    {
        _samples = samples.OrderByDescending(s => s.StartedUtc).ToList();
        _available = available;
    }

    public static DurationEstimator Unavailable { get; } = new([], available: false);

    public bool IsAvailable => _available;

    public DurationEstimate Estimate(StepKey key)
    {
        if (!_available) return DurationEstimate.Unavailable;

        var sameStep = _samples.Where(s =>
            s.Occurrence == key.Occurrence
            && string.Equals(s.StepTag, key.Tag, StringComparison.OrdinalIgnoreCase)
            // Samples saved before GroupPath existed match the Tag in any group.
            && (s.GroupPath is null || string.Equals(s.GroupPath, key.GroupPath, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var onAgent = sameStep.Where(s => string.Equals(s.Agent, key.Agent, StringComparison.OrdinalIgnoreCase)).Take(MedianOf).ToList();
        if (onAgent.Count > 0) return new(Median(onAgent.Select(s => s.DurationSeconds)), onAgent.Count, EstimateSource.SameAgent);

        var anyAgent = sameStep.Take(MedianOf).ToList();
        if (anyAgent.Count > 0) return new(Median(anyAgent.Select(s => s.DurationSeconds)), anyAgent.Count, EstimateSource.AnyAgent);

        return DurationEstimate.NoEstimate;
    }

    /// <summary>Median time from "restart sent" to "agent back" on this agent, else on any agent.</summary>
    public double? RebootSeconds(string agent)
    {
        var reboots = _samples.Where(s => s.RebootSeconds is not null).ToList();
        var onAgent = reboots.Where(s => string.Equals(s.Agent, agent, StringComparison.OrdinalIgnoreCase)).Take(MedianOf).ToList();
        var use = onAgent.Count > 0 ? onAgent : reboots.Take(MedianOf).ToList();
        return use.Count > 0 ? Median(use.Select(s => s.RebootSeconds!.Value)) : null;
    }

    public static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0) throw new ArgumentException("No values.", nameof(values));
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}

public interface IDurationEstimator
{
    Task<DurationEstimator> ForPipelineAsync(string pipeline, CancellationToken ct);
}

/// <summary>Estimates from the duration history (WPF controller).</summary>
public sealed class HistoryDurationEstimator(IActionDurationHistory history) : IDurationEstimator
{
    public async Task<DurationEstimator> ForPipelineAsync(string pipeline, CancellationToken ct)
        => new(await history.GetSamplesAsync(pipeline, ct).ConfigureAwait(false));
}

/// <summary>A host without history: every step reads "estimate unavailable", never a made-up number.</summary>
public sealed class UnavailableDurationEstimator : IDurationEstimator
{
    public Task<DurationEstimator> ForPipelineAsync(string pipeline, CancellationToken ct)
        => Task.FromResult(DurationEstimator.Unavailable);
}
