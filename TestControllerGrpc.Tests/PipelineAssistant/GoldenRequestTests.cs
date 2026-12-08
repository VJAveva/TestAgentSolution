using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using TestController.Persistence.PipelineAssistant;
using TestControllerGrpc.Core.PipelineAssistant;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.PipelineAssistant;

/// <summary>
/// Port of PipelineAssistant-Working.zip golden/run_golden.py: 17 request cases plus 6 extra checks.
/// Reference = golden/reference/*.xml (structural compare: element, attributes, child order).
/// </summary>
[Trait("Category", "PipelineAssistantGolden")]
public sealed class GoldenRequestTests : IDisposable
{
    private const string Marker = "(fixture - not a real password)";
    private static readonly string Golden = Repo.GoldenFolder;
    private static readonly string Params = Path.Combine(Golden, "fixtures", "Parameters");
    private static readonly string[] ReferenceFiles = ["Fleet10-WatchList.xml", "SPTest-WatchList.xml"];

    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "golden-" + Guid.NewGuid().ToString("N")[..8]);

    public GoldenRequestTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); } catch (IOException) { }
    }

    private static readonly KnowledgeBase Kb = KbLoader.Load(Repo.KbFolder);

    private static IReadOnlyList<TemplateConfig> Library() =>
        ReferenceFiles.SelectMany(f => WatchListXmlParser.Load(Path.Combine(Golden, "reference", f)).Templates).ToList();

    private static PipelineAssistantEngine Engine(ILearnStore? store = null) => new(Kb, Library(), store);

    private static Dictionary<string, XElement> ReferenceItems() =>
        ReferenceFiles
            .SelectMany(f => XDocument.Load(Path.Combine(Golden, "reference", f)).Descendants("WatchItem"))
            .ToDictionary(e => (string)e.Attribute("Tag")!, StringComparer.Ordinal);

    private static JsonElement Cases()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Golden, "requests.json")),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return doc.RootElement.GetProperty("cases").Clone();
    }

    public static TheoryData<string> CaseIds()
    {
        var data = new TheoryData<string>();
        foreach (var c in Cases().EnumerateArray()) data.Add(c.GetProperty("id").GetString()!);
        return data;
    }

    private static List<string> Strings(JsonElement c, string name) =>
        c.TryGetProperty(name, out var v) ? v.EnumerateArray().Select(x => x.GetString()!).ToList() : [];

    /// <summary>run_golden.py first_diff: element, every attribute value, then children in order.</summary>
    internal static string? FirstDiff(XElement a, XElement b, string path = "WatchItem")
    {
        if (a.Name != b.Name) return $"{path}: element {a.Name} != {b.Name}";
        foreach (var name in a.Attributes().Select(x => x.Name).Union(b.Attributes().Select(x => x.Name)).OrderBy(n => n.LocalName, StringComparer.Ordinal))
            if ((string?)a.Attribute(name) != (string?)b.Attribute(name))
                return $"{path}@{name}: got '{(string?)a.Attribute(name)}' want '{(string?)b.Attribute(name)}'";
        var ca = a.Elements().ToList();
        var cb = b.Elements().ToList();
        if (ca.Count != cb.Count) return $"{path}: {ca.Count} children, want {cb.Count}";
        for (var i = 0; i < ca.Count; i++)
            if (FirstDiff(ca[i], cb[i], $"{path}/{ca[i].Name}[{i}]") is { } d) return d;
        return null;
    }

    [Theory]
    [MemberData(nameof(CaseIds))]
    public void Request_Should_ProduceTheHandBuiltPipelines_When_TypedAsInTheGoldenFile(string id)
    {
        var c = Cases().EnumerateArray().Single(x => x.GetProperty("id").GetString() == id);
        var answers = c.TryGetProperty("answers", out var a)
            ? a.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)
            : new Dictionary<string, string>();

        var res = Engine().Run(new AssistantRequest(c.GetProperty("request").GetString()!, Params, Answers: answers));

        if (c.TryGetProperty("expect_questions", out _))
        {
            Assert.Equal(Strings(c, "expect_questions"), res.Questions.Select(q => q.Id));
            return;
        }

        Assert.True(res.Questions.Count == 0, $"unexpected questions {string.Join(", ", res.Questions.Select(q => q.Id))}");
        Assert.Equal(Strings(c, "expect").Order(StringComparer.Ordinal), res.Pipelines.Select(p => p.Tag).Order(StringComparer.Ordinal));

        var reference = ReferenceItems();
        foreach (var p in res.Pipelines.Where(p => reference.ContainsKey(p.Tag)))
        {
            var diff = FirstDiff(XElement.Parse(p.Xml), reference[p.Tag]);
            Assert.True(diff is null, $"{p.Tag}: {diff}");
        }

        var fails = res.Problems.Where(x => x.Level == "FAIL").Select(x => x.Rule).Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(Strings(c, "problems").Order(StringComparer.Ordinal), fails);

        if (c.TryGetProperty("expect_confirmations", out var n))
            Assert.Equal(n.GetInt32(), res.Confirmations.Count);
    }

    /// <summary>The comparer must see a one-Ref difference, or every golden case would pass vacuously.</summary>
    [Fact]
    public void FirstDiff_Should_NameTheRef_When_AWarmTestTemplateDiffers()
    {
        var item = ReferenceItems()["SP2026-WARM Setup"];
        var changed = new XElement(item);
        changed.Descendants("Ref").Single(r => (string?)r.Attribute("TemplateID") == "RDIUseCase").SetAttributeValue("TemplateID", "WarmTests");

        Assert.Null(FirstDiff(item, new XElement(item)));
        Assert.Equal("WatchItem/Event[0]/ActionGroup[1]/ActionGroup[0]/Ref[4]@TemplateID: got 'WarmTests' want 'RDIUseCase'", FirstDiff(changed, item));
    }

    /// <summary>The golden parameter files with _WarmRDIFolder added (Fix-WarmRDIFolder.ps1).</summary>
    private string FixedParams()
    {
        var fixedDir = Path.Combine(_tmp, "Params-fixed");
        CopyDir(Params, fixedDir);
        foreach (var rel in new[] { "SP2023R2SP2", "SP2026", "SP2026R2" })
            EditJson(Path.Combine(fixedDir, rel, $"{rel}-pipeline-config.json"), d => d["Global"]!["_WarmRDIFolder"] = $@"C:\TestSetup\WarmRDI\{rel}");
        return fixedDir;
    }

    private static void CopyDir(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void EditJson(string path, Action<JsonNode> edit)
    {
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        edit(node);
        File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    [Fact]
    public void WarmForAllReleases_Should_HaveNoProblems_When_WarmRdiFolderIsAdded()
    {
        var res = Engine().Run(new AssistantRequest("warm setup for all releases", FixedParams()));

        Assert.Empty(res.Problems);
    }

    [Fact]
    public void Proposal_Should_FailNoPlaceholder_When_ThePasswordIsStillAPlaceholder()
    {
        var ph = Path.Combine(_tmp, "Params-ph");
        CopyDir(FixedParams(), ph);
        EditJson(Path.Combine(ph, "SP2026", "SP2026-pipeline-config.json"), d => d["Global"]!["_RcloudPassword"] = "<copy from current file on JVGR22>");

        var res = Engine().Run(new AssistantRequest("SP2026 five nodes", ph));

        Assert.Contains(res.Problems, x => x.Rule == "NO_PLACEHOLDER");
    }

    private string EmptyWatchList()
    {
        var wl = Path.Combine(_tmp, "WatchList.xml");
        File.WriteAllText(wl, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<WatchList>\n</WatchList>\n");
        return wl;
    }

    [Fact]
    public void Apply_Should_WriteTheWatchListAndKeepPasswords_When_TheProposalIsClean()
    {
        var fixedDir = FixedParams();
        var wl = EmptyWatchList();

        var res = Engine().Run(new AssistantRequest("SP2023R2SP2 three nodes with patch", fixedDir, wl, Apply: true));

        Assert.StartsWith("Applied", res.Applied ?? "");
        Assert.Contains("SP2023R2SP2P01-Three Nodes", File.ReadAllText(wl));
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(fixedDir, "SP2023R2SP2", "SP2023R2SP2-pipeline-config.json")))!;
        Assert.Equal(Marker, (string?)config["Global"]!["_RcloudPassword"]);
        XDocument.Load(wl);
    }

    [Fact]
    public void Apply_Should_AddNothing_When_RunTwice()
    {
        var fixedDir = FixedParams();
        var wl = EmptyWatchList();
        Engine().Run(new AssistantRequest("SP2023R2SP2 three nodes with patch", fixedDir, wl, Apply: true));

        var res = Engine().Run(new AssistantRequest("SP2023R2SP2 three nodes with patch", fixedDir, wl, Apply: true));

        Assert.Contains(res.Problems, x => x.Level == "WARN");
        Assert.Contains("Nothing new", res.Applied ?? "");
    }

    [Fact]
    public void Apply_Should_BackUpTheWatchList_When_ItAddsPipelines()
    {
        var wl = EmptyWatchList();
        var before = File.ReadAllText(wl);

        var res = Engine().Run(new AssistantRequest("SP2023R2SP2 three nodes with patch", FixedParams(), wl, Apply: true));

        var backup = Assert.Single(res.ChangeSet!.Files, f => f.Path == wl).BackupPath;
        Assert.Equal(before, File.ReadAllText(backup));
    }

    // ── change set and undo ─────────────────────────────────────────────

    private const string PatchRequest = "SP2023R2SP2 three nodes with patch";
    private const string NewEntryRequest = "SP2023R2SP2 three nodes";

    private static string ParamFile(string dir) => Path.Combine(dir, "SP2023R2SP2", "SP2023R2SP2-pipeline-config.json");

    /// <summary>Fixed parameters without the SP2023R2SP2-Three Nodes entry, so Apply has one to add.</summary>
    private string ParamsWithoutEntry()
    {
        var dir = FixedParams();
        EditJson(ParamFile(dir), d => d["Pipelines"]!.AsObject().Remove("SP2023R2SP2-Three Nodes"));
        return dir;
    }

    [Fact]
    public void Apply_Should_OnlyInsertText_When_ItAddsTheParameterEntry()
    {
        var dir = ParamsWithoutEntry();
        var original = File.ReadAllText(ParamFile(dir));

        Engine().Run(new AssistantRequest(NewEntryRequest, dir, EmptyWatchList(), Apply: true));

        var updated = File.ReadAllText(ParamFile(dir));
        var prefix = 0;
        while (prefix < original.Length && original[prefix] == updated[prefix]) prefix++;
        Assert.True(updated.Length > original.Length);
        Assert.EndsWith(original[prefix..], updated, StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_Should_KeepTheBomAndCrlf_When_TheWatchListUsesThem()
    {
        var wl = Path.Combine(_tmp, "WatchList.xml");
        File.WriteAllBytes(wl, [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<WatchList>\r\n</WatchList>\r\n")]);

        var res = Engine().Run(new AssistantRequest(PatchRequest, FixedParams(), wl, Apply: true));

        Assert.Equal(ApplyStatus.Applied, res.Status);
        var bytes = File.ReadAllBytes(wl);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        var text = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.DoesNotMatch(@"(?<!\r)\n", text);
    }

    [Fact]
    public void Apply_Should_WriteNothing_When_TheProposalChangedSinceItWasShown()
    {
        var wl = EmptyWatchList();
        var before = File.ReadAllText(wl);

        var res = Engine().Run(new AssistantRequest(PatchRequest, FixedParams(), wl, Apply: true,
            Expected: [new ProposedPipeline("Other", "", "<WatchItem />")]));

        Assert.Equal(ApplyStatus.Stale, res.Status);
        Assert.Null(res.ChangeSet);
        Assert.Equal(before, File.ReadAllText(wl));
    }

    [Fact]
    public void Apply_Should_PutTheWatchListBack_When_AParameterFileCannotBeWritten()
    {
        var dir = ParamsWithoutEntry();
        var wl = EmptyWatchList();
        var before = File.ReadAllText(wl);
        File.SetAttributes(ParamFile(dir), FileAttributes.ReadOnly);
        try
        {
            var res = Engine().Run(new AssistantRequest(NewEntryRequest, dir, wl, Apply: true));

            Assert.Equal(ApplyStatus.Failed, res.Status);
            Assert.Equal(before, File.ReadAllText(wl));
        }
        finally
        {
            // the backup copies the read-only attribute too
            foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(ParamFile(dir))!))
                File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Undo_Should_RestoreEveryFile_When_NothingChangedSinceApply()
    {
        var dir = ParamsWithoutEntry();
        var wl = EmptyWatchList();
        var (wlBefore, paramBefore) = (File.ReadAllText(wl), File.ReadAllText(ParamFile(dir)));
        var res = Engine().Run(new AssistantRequest(NewEntryRequest, dir, wl, Apply: true));
        Assert.Equal(2, res.ChangeSet!.Files.Count);

        Assert.Null(ProposalApplier.Undo(res.ChangeSet));

        Assert.Equal(wlBefore, File.ReadAllText(wl));
        Assert.Equal(paramBefore, File.ReadAllText(ParamFile(dir)));
    }

    [Fact]
    public void Undo_Should_RefuseAndChangeNothing_When_AFileChangedAfterApply()
    {
        var dir = ParamsWithoutEntry();
        var wl = EmptyWatchList();
        var res = Engine().Run(new AssistantRequest(NewEntryRequest, dir, wl, Apply: true));
        File.AppendAllText(ParamFile(dir), " ");
        var applied = File.ReadAllText(wl);

        var refused = ProposalApplier.Undo(res.ChangeSet!);

        Assert.Contains("changed after the assistant wrote it", refused);
        Assert.Equal(applied, File.ReadAllText(wl));
    }

    // ── host service ────────────────────────────────────────────────────

    private sealed class Auth(bool allow) : TestControllerGrpc.Authorization.IAuthorizationService
    {
        public Task<TestControllerGrpc.Authorization.AuthDecision> CanAsync(TestControllerGrpc.Identity.IUserContext user,
            TestControllerGrpc.Authorization.Permission permission, string? resourceId = null, CancellationToken ct = default) =>
            Task.FromResult(allow ? TestControllerGrpc.Authorization.AuthDecision.Allow("test")
                                  : TestControllerGrpc.Authorization.AuthDecision.Deny("test", "no Pipeline_Author"));
    }

    private sealed class Audit : TestControllerGrpc.Authorization.IAuditWriter
    {
        public List<TestControllerGrpc.Authorization.AuditEntry> Entries { get; } = [];
        public void Enqueue(TestControllerGrpc.Authorization.AuditEntry entry) => Entries.Add(entry);
    }

    private static readonly TestControllerGrpc.Identity.IUserContext User =
        TestControllerGrpc.Identity.DefaultUser.ForClient(TestControllerGrpc.Identity.ClientKind.Wpf);

    private (PipelineAssistantService Service, string WatchList, Audit Audit) Service(bool allow = true)
    {
        var wl = EmptyWatchList();
        var audit = new Audit();
        var library = new WatchListConfig { Templates = Library().ToList() };
        return (new PipelineAssistantService(Kb, () => library, wl, FixedParams(), null, new Auth(allow), audit), wl, audit);
    }

    [Theory]
    [InlineData("pool", "Sanity (5 nodes)", "Sanity")]
    [InlineData("release", "All releases", "SP2023R2SP2+SP2026R2+SP2026")]
    [InlineData("release", "SP2026", "SP2026")]
    [InlineData("patch_release", "None", "None")]
    public void AnswerValue_Should_TurnTheChipIntoWhatTheEngineReads_When_AChipIsClicked(string id, string chip, string expected)
    {
        var (service, _, _) = Service();

        Assert.Equal(expected, service.AnswerValue(id, chip));
    }

    [Fact]
    public void Propose_Should_ReturnNoProposalId_When_TheAssistantAsksAQuestion()
    {
        var (service, _, _) = Service();

        var (id, result) = service.Propose("five nodes", null);

        Assert.Null(id);
        Assert.NotEmpty(result.Questions);
    }

    [Fact]
    public async Task ApplyAsync_Should_WriteOnceAndAudit_When_TheProposalIsApplied()
    {
        var (service, wl, audit) = Service();
        var (id, _) = service.Propose(PatchRequest, null);

        var first = await service.ApplyAsync(id!, User);
        var second = await service.ApplyAsync(id!, User);

        Assert.Equal(AssistantActionStatus.Applied, first.Status);
        Assert.Contains("SP2023R2SP2P01-Three Nodes", File.ReadAllText(wl));
        Assert.Equal(AssistantActionStatus.Expired, second.Status);
        var entry = Assert.Single(audit.Entries);
        Assert.Equal(("SP2023R2SP2P01-Three Nodes", "pipeline-assistant-applied"), (entry.ResourceId, entry.ReasonCode));
    }

    [Fact]
    public async Task ApplyAsync_Should_WriteNothing_When_TheCallerLacksPipelineAuthor()
    {
        var (service, wl, audit) = Service(allow: false);
        var before = File.ReadAllText(wl);
        var (id, _) = service.Propose(PatchRequest, null);

        var outcome = await service.ApplyAsync(id!, User);

        Assert.Equal(AssistantActionStatus.Denied, outcome.Status);
        Assert.Equal(before, File.ReadAllText(wl));
        Assert.Empty(audit.Entries);
    }

    [Fact]
    public async Task ApplyAsync_Should_WriteNothing_When_TheEditorHasUnsavedEdits()
    {
        var (service, wl, _) = Service();
        var before = File.ReadAllText(wl);
        service.HasUnsavedEdits = () => true;
        var (id, _) = service.Propose(PatchRequest, null);

        var outcome = await service.ApplyAsync(id!, User);

        Assert.Equal(AssistantActionStatus.Busy, outcome.Status);
        Assert.Equal(before, File.ReadAllText(wl));
    }

    [Fact]
    public async Task UndoAsync_Should_UndoOnlyTheLastChange_When_CalledTwice()
    {
        var (service, wl, audit) = Service();
        var before = File.ReadAllText(wl);
        var (id, _) = service.Propose(PatchRequest, null);
        await service.ApplyAsync(id!, User);

        var first = await service.UndoAsync(User);
        var second = await service.UndoAsync(User);

        Assert.Equal(AssistantActionStatus.Undone, first.Status);
        Assert.Equal(before, File.ReadAllText(wl));
        Assert.Equal(AssistantActionStatus.NothingToUndo, second.Status);
        Assert.Equal("pipeline-assistant-undone", audit.Entries[^1].ReasonCode);
    }

    [Fact]
    public void Assemble_Should_LeaveOutSmokeSanity_When_TheReleaseHasSmokeOff()
    {
        var noSmoke = new KnowledgeBase
        {
            Folder = Kb.Folder, Pools = Kb.Pools, Blocks = Kb.Blocks, Vocabulary = Kb.Vocabulary, Defaults = Kb.Defaults, Rules = Kb.Rules,
            Releases = Kb.Releases with { Releases = Kb.Releases.Releases.Select(r => r.Name == "SP2026" ? r with { Smoke = false } : r).ToList() },
        };

        var on = Engine().Run(new AssistantRequest("SP2026 five nodes", FixedParams()));
        var off = new PipelineAssistantEngine(noSmoke, Library(), null).Run(new AssistantRequest("SP2026 five nodes", FixedParams()));

        Assert.Contains("SmokeSanity", Assert.Single(on.Pipelines).Xml);
        Assert.DoesNotContain("SmokeSanity", Assert.Single(off.Pipelines).Xml);
    }

    [Fact]
    public void Learn_Should_UseANewWordWithoutAsking_When_AnsweredTheSameThreeTimes()
    {
        var fixedDir = FixedParams();
        var store = new SqliteLearnStore(Path.Combine(_tmp, "learn.db"));
        var answers = new Dictionary<string, string> { ["pool"] = "Sanity" };
        for (var i = 0; i < 3; i++)
            Engine(store).Run(new AssistantRequest("install on the jv boxes for sp2026", fixedDir, Answers: answers));

        var res = Engine(store).Run(new AssistantRequest("smoke on the jv boxes for sp2026r2", fixedDir));

        Assert.Empty(res.Questions);
        Assert.Equal("SP2026R2-Five Nodes", res.Pipelines[0].Tag);
    }

    [Fact]
    public void Learn_Should_KeepAsking_When_TheAnswersContradict()
    {
        var fixedDir = FixedParams();
        var store = new SqliteLearnStore(Path.Combine(_tmp, "learn2.db"));
        foreach (var pool in new[] { "Sanity", "Sanity", "Warm", "Sanity" })
            Engine(store).Run(new AssistantRequest("install on the jv boxes for sp2026", fixedDir,
                Answers: new Dictionary<string, string> { ["pool"] = pool }));

        var res = Engine(store).Run(new AssistantRequest("install on the jv boxes for sp2026", fixedDir));

        Assert.NotEmpty(res.Questions);
    }
}
