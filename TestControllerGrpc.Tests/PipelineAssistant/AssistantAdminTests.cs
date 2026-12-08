using TestController.Persistence.PipelineAssistant;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Core.PipelineAssistant;
using TestControllerGrpc.Identity;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels.PipelineAssistant;

namespace TestControllerGrpc.Tests.PipelineAssistant;

public sealed class AssistantAdminTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pa-admin-" + Guid.NewGuid().ToString("N")[..8]);

    public AssistantAdminTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static ProposalRecord Row(long id, int minute, bool accepted, int questions = 0, params string[] tags) =>
        new(id, T0.AddMinutes(minute), tags, accepted, 0, questions);

    // ── metrics ─────────────────────────────────────────────────────────

    [Fact]
    public void Metrics_Should_CountQuestionsEditsWaitsAndFirstRuns_When_TwoRequestsWereAccepted()
    {
        IReadOnlyList<ProposalRecord> rows =
        [
            Row(1, 0, false, questions: 2),          // asked release and pool
            Row(2, 1, false, 0, "A"),                // first proposal
            Row(3, 2, false, 0, "A"),                // proposal after an edit
            Row(4, 4, true, 0, "A"),                 // accepted 4 min after the request
            Row(5, 10, false, 0, "B", "C"),
            Row(6, 11, true, 0, "B", "C"),           // accepted 1 min after
        ];

        var m = AssistantAdmin.Metrics(rows, new Dictionary<string, bool> { ["A"] = true, ["B"] = false });

        Assert.Equal((4, 2, 3), (m.Requests, m.Accepts, m.PipelinesAdded));
        Assert.Equal(2.0 / 3, m.QuestionsPerPipeline!.Value, 6);
        Assert.Equal(0.5, m.EditsAfterProposal);
        Assert.Equal((0.5, 2), (m.FirstRunPassRate, m.FirstRunsKnown));
        Assert.Equal(TimeSpan.FromMinutes(4), m.MedianRequestToAccepted);
    }

    [Fact]
    public void Metrics_Should_BeEmpty_When_NothingWasAccepted()
    {
        var m = AssistantAdmin.Metrics([Row(1, 0, false, 0, "A")], new Dictionary<string, bool>());

        Assert.Null(m.QuestionsPerPipeline);
        Assert.Null(m.EditsAfterProposal);
        Assert.Null(m.FirstRunPassRate);
        Assert.Null(m.MedianRequestToAccepted);
    }

    // ── learned words ───────────────────────────────────────────────────

    [Fact]
    public void LearnedWords_Should_ShowStatusAndEvidence_When_AnswersAgreeOrDisagree()
    {
        IReadOnlyList<SynonymEvidence> rows =
        [
            new("big box", "pool", "Sanity", 3, T0, T0.AddDays(6)),
            new("small", "pool", "Sanity", 1, T0, T0),
            new("odd", "pool", "Sanity", 2, T0, T0),
            new("odd", "pool", "Warm", 1, T0.AddDays(1), T0.AddDays(1)),
        ];

        var words = AssistantAdmin.LearnedWords(rows, promoteAfter: 3);

        Assert.Equal([("big box", LearnedStatus.Learned), ("small", LearnedStatus.Candidate), ("odd", LearnedStatus.Contradicted)],
            words.Select(w => (w.Phrase, w.Status)));
        Assert.Equal("Sanity x3 (2026-12-01 to 2026-12-07)", words[0].Evidence);
        Assert.Null(words[2].Value);
        Assert.Equal("Sanity x2 (2026-12-01), Warm x1 (2026-12-02)", words[2].Evidence);
    }

    // ── store ───────────────────────────────────────────────────────────

    private string Db => Path.Combine(_root, "learn.db");

    [Fact]
    public void Forget_Should_RemoveOnlyThatPhraseInThatSlot_When_Reverted()
    {
        var store = new SqliteLearnStore(Db);
        for (var i = 0; i < 3; i++) store.ObserveSynonym("big box", "pool", "Sanity");
        store.ObserveSynonym("other", "pool", "Warm");

        Assert.Equal(3, store.Forget("big box", "pool"));

        var left = Assert.Single(store.Synonyms());
        Assert.Equal("other", left.Phrase);
        Assert.False(store.Learned("pool", 1).ContainsKey("big box"));
    }

    [Fact]
    public void RecordFirstRun_Should_KeepOnlyTheFirstRunOfAnAcceptedPipeline_When_RunsArrive()
    {
        var store = new SqliteLearnStore(Db);
        store.Record("r", "{}", ["New"], accepted: false, problems: 0);
        store.Record("r", "{}", ["New"], accepted: true, problems: 0);
        var accepted = store.Proposals().Single(p => p.Accepted).At;

        store.RecordFirstRun("New", passed: false, accepted.AddSeconds(-5));   // older than the accept: not ours
        store.RecordFirstRun("Old", passed: true, accepted.AddMinutes(1));     // never accepted
        store.RecordFirstRun("New", passed: true, accepted.AddMinutes(1));
        store.RecordFirstRun("New", passed: false, accepted.AddMinutes(2));    // second run

        Assert.Equal(new Dictionary<string, bool> { ["New"] = true }, store.FirstRuns());
    }

    [Fact]
    public void Constructor_Should_AddTheQuestionsColumn_When_TheFileIsFromPart2()
    {
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE proposal(id INTEGER PRIMARY KEY, request TEXT, slots TEXT, tags TEXT,
                                      accepted INTEGER NOT NULL, problems INTEGER NOT NULL, ts TEXT NOT NULL);
                INSERT INTO proposal(request, slots, tags, accepted, problems, ts) VALUES('r', '{}', '["A"]', 1, 0, '2026-12-07T10:00:00');
                """;
            cmd.ExecuteNonQuery();
        }

        var store = new SqliteLearnStore(Db);
        store.Record("q", "{}", [], accepted: false, problems: 0, questions: 2);

        Assert.Equal([0, 2], store.Proposals().Select(p => p.Questions));
    }

    // ── engine and service ──────────────────────────────────────────────

    private PipelineAssistantService Service(SqliteLearnStore store, IAuthorizationService auth, List<AuditEntry> audit)
    {
        var library = new WatchListConfig
        {
            Templates = new[] { "Fleet10-WatchList.xml", "SPTest-WatchList.xml" }
                .SelectMany(f => WatchListXmlParser.Load(Path.Combine(Repo.GoldenFolder, "reference", f)).Templates).ToList(),
        };
        var wl = Path.Combine(_root, "WatchList.xml");
        File.WriteAllText(wl, "<WatchList>\n</WatchList>\n");
        return new PipelineAssistantService(KbLoader.Load(Repo.KbFolder), () => library, wl,
            Path.Combine(Repo.GoldenFolder, "fixtures", "Parameters"), store, auth, new Audit(audit));
    }

    [Fact]
    public void Propose_Should_RecordTheQuestionRound_When_TheAssistantAsks()
    {
        var store = new SqliteLearnStore(Db);

        Service(store, new Auth(true), []).Propose("five nodes", null);

        Assert.Equal(1, Assert.Single(store.Proposals()).Questions);
    }

    [Fact]
    public async Task ForgetAsync_Should_AuditTheRevert_When_AllowedAndRefuse_When_Denied()
    {
        var store = new SqliteLearnStore(Db);
        store.ObserveSynonym("big box", "pool", "Sanity");
        var audit = new List<AuditEntry>();

        var denied = await Service(store, new Auth(false), audit).ForgetAsync("big box", "pool", User);
        Assert.Equal(AssistantActionStatus.Denied, denied.Status);
        Assert.Single(store.Synonyms());

        var done = await Service(store, new Auth(true), audit).ForgetAsync("big box", "pool", User);
        Assert.Equal(AssistantActionStatus.Undone, done.Status);
        Assert.Empty(store.Synonyms());
        Assert.Equal(("pool:big box", "pipeline-assistant-word-reverted"), (audit.Single().ResourceId, audit.Single().ReasonCode));
    }

    [Fact]
    public void OnRunArchived_Should_RecordPassOnlyForACompletedRun_And_IgnoreACancelledOne()
    {
        var store = new SqliteLearnStore(Db);
        store.Record("r", "{}", ["A", "B", "C"], accepted: true, problems: 0);
        var service = Service(store, new Auth(true), []);
        var cancelled = new ExecutionSession { WatchItemTag = "C", State = SessionState.Completed };
        cancelled.RequestCancellation();

        service.OnRunArchived(new ExecutionSession { WatchItemTag = "A", State = SessionState.Completed, StartedUtc = DateTime.UtcNow.AddMinutes(1) });
        service.OnRunArchived(new ExecutionSession { WatchItemTag = "B", State = SessionState.PartialFailure, StartedUtc = DateTime.UtcNow.AddMinutes(1) });
        service.OnRunArchived(cancelled);

        Assert.Equal(new Dictionary<string, bool> { ["A"] = true, ["B"] = false }, store.FirstRuns());
    }

    // ── WPF admin card ──────────────────────────────────────────────────

    [Fact]
    public async Task RevertCommand_Should_ForgetTheWordAndRefresh_When_Clicked()
    {
        var store = new SqliteLearnStore(Db);
        for (var i = 0; i < 3; i++) store.ObserveSynonym("big box", "pool", "Sanity");
        var options = new Options<TestControllerGrpc.Configuration.RbacOptions>(new() { Enabled = false });
        var vm = new PipelineAssistantAdminViewModel(Service(store, new Auth(true), []), new CurrentUserHolder(options));
        var word = Assert.Single(vm.Words);
        Assert.Equal(LearnedStatus.Learned, word.Status);

        await vm.RevertCommand.ExecuteAsync(word);

        Assert.Empty(vm.Words);
        Assert.Contains("Forgot \"big box\"", vm.Status);
    }

    [Theory]
    [InlineData(null, "-")]
    [InlineData(45d, "45 s")]
    [InlineData(130d, "2 min 10 s")]
    [InlineData(3725d, "1 h 2 min")]
    public void Duration_Should_ReadPlainly_When_Shown(double? seconds, string expected) =>
        Assert.Equal(expected, PipelineAssistantAdminViewModel.Duration(seconds is { } s ? TimeSpan.FromSeconds(s) : null));

    private static readonly IUserContext User = DefaultUser.ForClient(ClientKind.Wpf);

    private sealed class Auth(bool allow) : IAuthorizationService
    {
        public Task<AuthDecision> CanAsync(IUserContext user, Permission permission, string? resourceId = null, CancellationToken ct = default) =>
            Task.FromResult(allow ? AuthDecision.Allow("test") : AuthDecision.Deny("test", "no"));
    }

    private sealed class Audit(List<AuditEntry> entries) : IAuditWriter
    {
        public void Enqueue(AuditEntry entry) => entries.Add(entry);
    }

    private sealed class Options<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
