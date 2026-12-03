using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.ViewModels;

public enum TokenFieldKind
{
    Text,
    /// <summary>Several lines (Parameters, Body): the resolved preview scrolls.</summary>
    Multiline,
    /// <summary>From / To / Cc: each resolved address as a chip, with a count.</summary>
    Recipients,
    /// <summary>Attachment / Embed: each resolved path on its own line with its state, and the total size.</summary>
    Files,
}

/// <summary>
/// One token-bearing field of Node Properties: the editable raw text and, under it, what the run will use. Shared by
/// every action editor (see Views/Controls/TokenField.xaml) so each field resolves, masks and warns the same way.
/// </summary>
public sealed partial class TokenFieldVM : ObservableObject
{
    private readonly Func<string> _get;
    private readonly Action<string> _set;

    public TokenFieldVM(TreeNodeViewModel node, string label, Func<string> get, Action<string> set,
        TokenFieldKind kind = TokenFieldKind.Text, bool hasEditor = true, bool masked = false)
    {
        Node = node;
        Label = label;
        Kind = kind;
        HasEditor = hasEditor;
        IsMasked = masked;
        _get = get;
        _set = set;
        Refresh();
    }

    public TreeNodeViewModel Node { get; }
    public string Label { get; }
    public string ResolvedName => $"Resolved {Label.ToLowerInvariant()}";
    public TokenFieldKind Kind { get; }
    public bool HasEditor { get; }

    /// <summary>Credential field: every resolved character is masked, not only tokens with secret-looking names.</summary>
    public bool IsMasked { get; }
    public bool IsMultiline => Kind == TokenFieldKind.Multiline;
    public bool IsRecipients => Kind == TokenFieldKind.Recipients;
    public bool IsFiles => Kind == TokenFieldKind.Files;

    /// <summary>The raw field text, with [_Tokens].</summary>
    public string Value
    {
        get => _get();
        set => _set(value);
    }

    [ObservableProperty] private IReadOnlyList<DisplaySegment> _segments = [];
    [ObservableProperty] private string _resolvedText = "";
    [ObservableProperty] private bool _hasValue;
    [ObservableProperty] private bool _hasNoContext;

    /// <summary>"Resolved for Sanity's Initialize values" or "Values used in run 3f2a1c".</summary>
    [ObservableProperty] private string _sourceText = "";

    /// <summary>"Ok", "Warn", "Error" or "" (empty field): drives the status icon at the right.</summary>
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _statusText = "";

    public ObservableCollection<RecipientChip> Recipients { get; } = [];
    [ObservableProperty] private string _countText = "";

    public ObservableCollection<FileLine> Files { get; } = [];
    [ObservableProperty] private string _totalSizeText = "";
    [ObservableProperty] private bool _isOverSizeLimit;

    /// <summary>Re-reads the raw value and re-resolves it; called when the field or the pipeline's values change.</summary>
    public void Refresh()
    {
        var raw = _get() ?? "";
        OnPropertyChanged(nameof(Value));
        HasValue = raw.Trim().Length > 0;
        HasNoContext = Node.HasNoTokenContext && raw.Contains('[');

        SourceText = HasNoContext ? TokenDisplay.NoContextHint
            : Node.HasSessionValues ? Node.ValuesSourceLabel
            : Node.TokenScope is { } scope ? $"Resolved for {scope}'s Initialize values"
            : "";

        var described = Node.Describe(raw);
        var segments = IsMasked ? Mask(Node.SegmentsOf(raw)) : Node.SegmentsOf(raw);
        ResolvedText = HasNoContext ? TokenDisplay.NoContextHint : PlainText(segments);
        Segments = HasNoContext ? [new DisplaySegment(TokenDisplay.NoContextHint, null)] : segments;

        var problems = new List<string>();
        var warnings = new List<string>();
        foreach (var t in described.Tokens.Where(t => !t.IsResolved))
            problems.Add($"[{t.Name}] not set");

        Recipients.Clear();
        Files.Clear();
        CountText = "";
        TotalSizeText = "";
        IsOverSizeLimit = false;

        if (IsRecipients && !HasNoContext)
        {
            foreach (var r in MailLists.Recipients(ResolvedText))
            {
                Recipients.Add(new RecipientChip(r.Text, r.Problem));
                if (!r.IsValid && !r.Text.Contains("[_", StringComparison.Ordinal)) problems.Add($"'{r.Text}' is {r.Problem}");
            }
            CountText = HasValue ? MailLists.CountText(TitleCase(Label), Recipients.Count) : "";
        }

        if (IsFiles && !HasNoContext)
        {
            var files = MailLists.InspectFiles(ResolvedText, Probe, MailLists.ProducedFolders(Node.EarlierStepCommandLines()));
            foreach (var f in files)
            {
                Files.Add(FileLine.From(f));
                if (f.State is MailFileState.NotFound) warnings.Add($"{f.Path} not found");
                if (f.State is MailFileState.Denied) warnings.Add($"{f.Path} could not be checked");
            }
            var total = MailLists.TotalBytes(files);
            if (files.Count > 0) TotalSizeText = $"Total {MailLists.Size(total)}";
            IsOverSizeLimit = total > MailLists.LargeAttachmentBytes;
            if (IsOverSizeLimit) warnings.Add($"over {MailLists.Size(MailLists.LargeAttachmentBytes)} - many mail servers refuse it");
        }

        (Status, StatusText) = !HasValue ? ("", "")
            : HasNoContext ? ("Warn", TokenDisplay.NoContextHint)
            : problems.Count > 0 ? ("Error", string.Join(Environment.NewLine, problems))
            : warnings.Count > 0 ? ("Warn", string.Join(Environment.NewLine, warnings))
            : ("Ok", SourceText);
    }

    private static IReadOnlyList<DisplaySegment> Mask(IReadOnlyList<DisplaySegment> segments)
        => segments.Select(s => s.Token switch
        {
            null => new DisplaySegment(TokenDisplay.Mask, null),
            { IsResolved: true } t => new DisplaySegment(TokenDisplay.Mask, t with { Value = TokenDisplay.Mask, IsSecret = true }),
            _ => s,
        }).ToList();

    private static string PlainText(IEnumerable<DisplaySegment> segments) => string.Concat(segments.Select(s => s.Text));

    private static string TitleCase(string label)
        => label.Length == 0 ? label : char.ToUpperInvariant(label[0]) + label[1..].ToLowerInvariant();

    /// <summary>Recent probes, so typing in a field does not hit a network share on every key press.</summary>
    private static readonly ConcurrentDictionary<string, (MailFileProbe Probe, DateTime At)> ProbeCache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static Func<string, MailFileProbe> Probe { get; set; } = path =>
    {
        if (ProbeCache.TryGetValue(path, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromSeconds(30)) return hit.Probe;
        MailFileProbe probe;
        try
        {
            var info = new FileInfo(path);
            probe = info.Exists ? new MailFileProbe(true, info.Length) : new MailFileProbe(false, null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
        {
            probe = new MailFileProbe(false, null, Denied: ex is UnauthorizedAccessException);
        }
        ProbeCache[path] = (probe, DateTime.UtcNow);
        return probe;
    };
}

public sealed record RecipientChip(string Text, string? Problem)
{
    public bool IsValid => Problem is null;
    public string Tooltip => Problem is null ? Text : $"{Text}: {Problem}";
}

public sealed record FileLine(string Path, string StateText, string Tone)
{
    public static FileLine From(MailFileStatus f) => f.State switch
    {
        MailFileState.Found => new(f.Path, f.SizeBytes is { } b ? $"found ({MailLists.Size(b)})" : "found", "Ok"),
        MailFileState.WillBeCreated => new(f.Path, "will be created by an earlier step in this run", "Info"),
        MailFileState.Denied => new(f.Path, "could not be checked (access denied)", "Warn"),
        MailFileState.Unresolved => new(f.Path, "not set", "Error"),
        _ => new(f.Path, "not found", "Warn"),
    };
}
