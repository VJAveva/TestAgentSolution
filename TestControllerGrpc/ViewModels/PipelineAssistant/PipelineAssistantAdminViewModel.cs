using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestControllerGrpc.Core.PipelineAssistant;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.ViewModels.PipelineAssistant;

/// <summary>Admin card: what the assistant learned (with Revert) and how well its proposals do.</summary>
public sealed partial class PipelineAssistantAdminViewModel : ObservableObject
{
    private readonly PipelineAssistantService _service;
    private readonly CurrentUserHolder _user;

    public PipelineAssistantAdminViewModel(PipelineAssistantService service, CurrentUserHolder user)
    {
        _service = service;
        _user = user;
        Refresh();
    }

    public ObservableCollection<LearnedWord> Words { get; } = [];

    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _questionsPerPipeline = "";
    [ObservableProperty] private string _editsAfterProposal = "";
    [ObservableProperty] private string _firstRunPassRate = "";
    [ObservableProperty] private string _requestToAccepted = "";
    [ObservableProperty] private string _totals = "";

    public int PromoteAfter => _service.Kb.Defaults.Learning.PromoteAfter;

    [RelayCommand]
    private void Refresh()
    {
        var (words, m) = _service.Admin();
        Words.Clear();
        foreach (var w in words) Words.Add(w);
        QuestionsPerPipeline = Number(m.QuestionsPerPipeline);
        EditsAfterProposal = Number(m.EditsAfterProposal);
        FirstRunPassRate = m.FirstRunPassRate is { } rate
            ? $"{rate:P0} ({m.FirstRunsKnown} of {m.PipelinesAdded} added pipelines have run)"
            : m.PipelinesAdded == 0 ? "-" : $"no first run yet ({m.PipelinesAdded} added)";
        RequestToAccepted = Duration(m.MedianRequestToAccepted);
        Totals = $"{m.Requests} request(s), {m.Accepts} accepted, {m.PipelinesAdded} pipeline(s) added";
    }

    [RelayCommand]
    private async Task Revert(LearnedWord word)
    {
        var outcome = await _service.ForgetAsync(word.Phrase, word.Slot, _user.User);
        Status = outcome.Message;
        Refresh();
    }

    internal static string Number(double? value) => value is { } v ? v.ToString("0.0", CultureInfo.InvariantCulture) : "-";

    internal static string Duration(TimeSpan? value) => value switch
    {
        null => "-",
        { TotalMinutes: < 1 } d => $"{d.Seconds} s",
        { TotalHours: < 1 } d => $"{(int)d.TotalMinutes} min {d.Seconds} s",
        { } d => $"{(int)d.TotalHours} h {d.Minutes} min",
    };
}
