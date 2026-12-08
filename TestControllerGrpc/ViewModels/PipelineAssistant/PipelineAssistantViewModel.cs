using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Core.PipelineAssistant;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.ViewModels.PipelineAssistant;

public sealed record AnswerChip(string QuestionId, string Label);

public sealed class QuestionItem(AssistantQuestion question)
{
    public string Text { get; } = question.Text;
    public IReadOnlyList<AnswerChip> Chips { get; } = question.Chips.Select(c => new AnswerChip(question.Id, c)).ToList();
}

public sealed partial class ProposalCard(ProposedPipeline pipeline) : ObservableObject
{
    [ObservableProperty] private bool _showXml;

    public string Tag { get; } = pipeline.Tag;
    public string Summary { get; } = pipeline.Summary;
    public string Xml { get; } = pipeline.Xml;
}

public sealed record ProblemRow(string Level, string Rule, string Pipeline, string Text, string Fix)
{
    public bool IsFail => Level == "FAIL";
}

/// <summary>
/// "Describe the pipeline": one sentence, chips for the questions, a proposal card, then Accept as one change set
/// with one Undo. Accept and Undo are re-checked by the service; the gate here is UX only.
/// </summary>
public sealed partial class PipelineAssistantViewModel : ObservableObject
{
    private readonly PipelineAssistantService _service;
    private readonly CapabilityChecker _capabilities;
    private readonly CurrentUserHolder _user;
    private readonly Action<string>? _beforeWrite;
    private readonly Dictionary<string, string> _answers = new(StringComparer.Ordinal);

    /// <param name="beforeWrite">Called before Accept or Undo writes, so the reload that follows is re-validated.</param>
    public PipelineAssistantViewModel(
        PipelineAssistantService service, CapabilityChecker capabilities, CurrentUserHolder user, Action<string>? beforeWrite = null)
    {
        _service = service;
        _capabilities = capabilities;
        _user = user;
        _beforeWrite = beforeWrite;
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DescribeCommand))]
    private string _requestText = "";

    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _statusIsError;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DescribeCommand), nameof(AcceptCommand), nameof(UndoCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptCommand))]
    [NotifyPropertyChangedFor(nameof(HasProposal))]
    private string? _proposalId;

    public ObservableCollection<QuestionItem> Questions { get; } = [];
    public ObservableCollection<string> Confirmations { get; } = [];
    public ObservableCollection<string> Notes { get; } = [];
    public ObservableCollection<ProposalCard> Pipelines { get; } = [];
    public ObservableCollection<ProblemRow> Problems { get; } = [];

    public bool CanAuthor => _capabilities.Can(Permission.Pipeline_Author);
    public bool HasProposal => ProposalId is not null;
    public bool HasQuestions => Questions.Count > 0;

    private bool CanDescribe() => !IsBusy && !string.IsNullOrWhiteSpace(RequestText);

    [RelayCommand(CanExecute = nameof(CanDescribe))]
    private void Describe()
    {
        _answers.Clear();
        Run();
    }

    [RelayCommand]
    private void Answer(AnswerChip chip)
    {
        _answers[chip.QuestionId] = chip.Label;
        Run();
    }

    private bool CanAccept() => !IsBusy && ProposalId is not null && CanAuthor && Problems.All(p => !p.IsFail);

    [RelayCommand(CanExecute = nameof(CanAccept))]
    private async Task Accept()
    {
        IsBusy = true;
        try
        {
            _beforeWrite?.Invoke("Pipeline Assistant apply");
            var outcome = await _service.ApplyAsync(ProposalId!, _user.User);
            Show(outcome.Message, outcome.Status is not (AssistantActionStatus.Applied or AssistantActionStatus.NothingNew));
            if (outcome.Status == AssistantActionStatus.Applied) ClearProposal();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanUndo() => !IsBusy && CanAuthor && _service.LastChange is not null;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task Undo()
    {
        IsBusy = true;
        try
        {
            _beforeWrite?.Invoke("Pipeline Assistant undo");
            var outcome = await _service.UndoAsync(_user.User);
            Show(outcome.Message, outcome.Status != AssistantActionStatus.Undone);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Back to the sentence: the proposal is dropped, the text stays for editing.</summary>
    [RelayCommand]
    private void Edit()
    {
        ClearProposal();
        Status = "";
    }

    private void Run()
    {
        ClearProposal();
        var (id, result) = _service.Propose(RequestText.Trim(), _answers);
        foreach (var q in result.Questions) Questions.Add(new QuestionItem(q));
        foreach (var c in result.Confirmations) Confirmations.Add(c);
        foreach (var n in result.Notes) Notes.Add(n);
        foreach (var p in result.Pipelines) Pipelines.Add(new ProposalCard(p));
        foreach (var p in result.Problems) Problems.Add(new ProblemRow(p.Level, p.Rule, p.Pipeline, p.Text, _service.FixFor(p.Rule)));
        ProposalId = id;
        OnPropertyChanged(nameof(HasQuestions));
        AcceptCommand.NotifyCanExecuteChanged();

        var fails = Problems.Count(p => p.IsFail);
        Show(result.Questions.Count > 0 ? "I need one answer."
            : fails > 0 ? $"{Pipelines.Count} pipeline(s) proposed; {fails} problem(s) must be fixed before Accept."
            : $"{Pipelines.Count} pipeline(s) proposed. Accept adds them to the WatchList; Undo takes them out again.", false);
    }

    private void ClearProposal()
    {
        Questions.Clear();
        Confirmations.Clear();
        Notes.Clear();
        Pipelines.Clear();
        Problems.Clear();
        ProposalId = null;
        OnPropertyChanged(nameof(HasQuestions));
        UndoCommand.NotifyCanExecuteChanged();
    }

    private void Show(string message, bool isError)
    {
        Status = message;
        StatusIsError = isError;
        UndoCommand.NotifyCanExecuteChanged();
    }
}
