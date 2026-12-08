using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TestController.WebApi.Services;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Core.PipelineAssistant;
using TestControllerGrpc.Features;
using TestControllerGrpc.Identity;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestController.WebApi.Tests.PipelineAssistant;

/// <summary>/api/pipeline-assistant/* over the real WebApi pipeline with an assistant registered, as the controller app serves it.</summary>
public sealed class PipelineAssistantEndpointTests : IClassFixture<TestWebAppFactory>, IDisposable
{
    private const string Request = "SP2023R2SP2 three nodes with patch";
    private const string Tag = "SP2023R2SP2P01-Three Nodes";

    private readonly TestWebAppFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"PAE_{Guid.NewGuid():N}");
    private readonly string _watchList;
    private readonly RecordingAudit _audit = new();

    public PipelineAssistantEndpointTests(TestWebAppFactory factory)
    {
        _factory = factory;
        var golden = Path.Combine(RepoRoot(), "TestControllerGrpc.Tests", "PipelineAssistant", "Golden");
        foreach (var file in Directory.EnumerateFiles(Path.Combine(golden, "fixtures", "Parameters"), "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(_root, "Parameters", Path.GetRelativePath(Path.Combine(golden, "fixtures", "Parameters"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        _watchList = Path.Combine(_root, "WatchList.xml");
        File.WriteAllText(_watchList, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<WatchList>\n</WatchList>\n");
        Library = new[] { "Fleet10-WatchList.xml", "SPTest-WatchList.xml" }
            .SelectMany(f => WatchListXmlParser.Load(Path.Combine(golden, "reference", f)).Templates).ToList();
        Kb = KbLoader.Load(Path.Combine(RepoRoot(), "pipelines", "kb"));
    }

    private IReadOnlyList<TemplateConfig> Library { get; }
    private KnowledgeBase Kb { get; }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TestAgentSolution.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("TestAgentSolution.sln not found above the test output.");
    }

    private PipelineAssistantService Assistant() => new(
        Kb, () => new WatchListConfig { Templates = Library.ToList() }, _watchList, Path.Combine(_root, "Parameters"),
        null, new AllowAll(), _audit);

    private const string FeatureOn = """{ "Features": { "PipelineAssistant": true } }""";

    private HttpClient Client(PipelineAssistantService? assistant = null, bool withAssistant = true,
        string? featuresJson = FeatureOn, string[]? securedCapabilities = null) =>
        _factory.WithWebHostBuilder(builder =>
        {
            if (securedCapabilities is not null) builder.UseSetting("RBAC:Enabled", "true");
            builder.ConfigureTestServices(services =>
            {
                if (withAssistant) services.AddSingleton(assistant ?? Assistant());
                if (featuresJson is not null)
                {
                    var file = Path.Combine(_root, $"{Guid.NewGuid():N}.json");
                    File.WriteAllText(file, featuresJson);
                    foreach (var d in services.Where(s => s.ServiceType == typeof(IFeatureGate)).ToList()) services.Remove(d);
                    services.AddSingleton<IFeatureGate>(new FeatureGate(file, watch: false));
                }
                if (securedCapabilities is not null)
                {
                    foreach (var d in services.Where(s => s.ServiceType == typeof(TestController.Api.Security.IRemoteCapabilityResolver)).ToList())
                        services.Remove(d);
                    services.AddSingleton<TestController.Api.Security.IRemoteCapabilityResolver>(
                        new StubCapabilityResolver(securedCapabilities.ToHashSet(StringComparer.Ordinal)));
                }
            });
        }).CreateClient();

    private static HttpClient AsWpf(HttpClient client)
    {
        client.DefaultRequestHeaders.Add("X-Source", "WPF");
        return client;
    }

    private static Task<HttpResponseMessage> Propose(HttpClient client, string text = Request) =>
        client.PostAsJsonAsync("/api/pipeline-assistant/propose", new { request = text });

    private static async Task<string> ProposalId(HttpClient client)
    {
        using var doc = JsonDocument.Parse(await (await Propose(client)).Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("proposalId").GetString()!;
    }

    private static Task<HttpResponseMessage> Call(HttpClient client, string route) => route switch
    {
        "propose" => Propose(client),
        "apply" => client.PostAsJsonAsync("/api/pipeline-assistant/apply", new { proposalId = new string('a', 32) }),
        "admin" => client.GetAsync("/api/pipeline-assistant/admin"),
        "forget" => client.PostAsJsonAsync("/api/pipeline-assistant/admin/forget", new { phrase = "big box", slot = "pool" }),
        _ => client.PostAsync("/api/pipeline-assistant/undo", null),
    };

    // ── admin card ──────────────────────────────────────────────────────

    [Fact]
    public async Task Admin_Should_ReturnWordsAndMetrics_When_CalledByAnAuthor()
    {
        var response = await Call(Client(securedCapabilities: ["Pipeline_Author"]), "admin");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("words").ValueKind);
        Assert.Equal(0, doc.RootElement.GetProperty("metrics").GetProperty("pipelinesAdded").GetInt32());
        Assert.True(doc.RootElement.GetProperty("promoteAfter").GetInt32() > 0);
    }

    [Fact]
    public async Task Forget_Should_Return403_When_DefaultModeWebClient()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Call(Client(), "forget")).StatusCode);
    }

    [Theory]
    [InlineData("""{ "phrase": "big box", "slot": "Pool!" }""")]
    [InlineData("""{ "phrase": "", "slot": "pool" }""")]
    public async Task Forget_Should_Return400_When_TheBodyIsInvalid(string json)
    {
        var response = await AsWpf(Client()).PostAsync("/api/pipeline-assistant/admin/forget",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ── permission and feature gate ─────────────────────────────────────

    [Theory]
    [InlineData("propose")]
    [InlineData("apply")]
    [InlineData("undo")]
    [InlineData("admin")]
    [InlineData("forget")]
    public async Task Endpoint_Should_Return403_When_SecuredCallerLacksPipelineAuthor(string route)
    {
        var before = File.ReadAllText(_watchList);

        var response = await Call(Client(securedCapabilities: ["Pipeline_View", "Pipeline_Trigger"]), route);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before, File.ReadAllText(_watchList));
    }

    [Theory]
    [InlineData("propose")]
    [InlineData("apply")]
    [InlineData("undo")]
    public async Task Endpoint_Should_Return404_When_PipelineAssistantFeatureIsOff(string route)
    {
        var response = await Call(AsWpf(Client(featuresJson: """{ "Features": { "PipelineAssistant": false } }""")), route);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Feature disabled", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Propose_Should_Return404_When_FeaturesJsonDoesNotMentionTheAssistant()
    {
        var response = await Propose(AsWpf(Client(featuresJson: """{ "Features": { } }""")));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Feature disabled", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Propose_Should_Return404_When_ThisHostHasNoAssistant()
    {
        var response = await Propose(Client(withAssistant: false));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("served by the controller app", await response.Content.ReadAsStringAsync());
    }

    // ── propose ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Propose_Should_ReturnThePipelineAndAProposalId_When_SecuredCallerHasPipelineAuthor()
    {
        var response = await Propose(Client(securedCapabilities: ["Pipeline_Author"]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Matches("^[0-9a-f]{32}$", doc.RootElement.GetProperty("proposalId").GetString());
        Assert.Equal(Tag, doc.RootElement.GetProperty("pipelines")[0].GetProperty("tag").GetString());
        Assert.True(doc.RootElement.GetProperty("canApply").GetBoolean());
    }

    [Fact]
    public async Task Propose_Should_AcceptChipLabelsAsAnswersAndExplainFails_When_Called()
    {
        var client = AsWpf(Client());

        var chips = await client.PostAsJsonAsync("/api/pipeline-assistant/propose",
            new { request = "SP2026", answers = new Dictionary<string, string> { ["pool"] = "Sanity (5 nodes)" } });
        var fail = await Propose(client, "SP2026R2 five nodes with patch");

        using var proposed = JsonDocument.Parse(await chips.Content.ReadAsStringAsync());
        Assert.Equal("SP2026-Five Nodes", proposed.RootElement.GetProperty("pipelines")[0].GetProperty("tag").GetString());
        using var failed = JsonDocument.Parse(await fail.Content.ReadAsStringAsync());
        var problem = failed.RootElement.GetProperty("problems").EnumerateArray().First(p => p.GetProperty("level").GetString() == "FAIL");
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("fix").GetString()));
        Assert.False(failed.RootElement.GetProperty("canApply").GetBoolean());
    }

    [Theory]
    [InlineData("""{ "request": "" }""")]
    [InlineData("""{ "request": "SP2026 five nodes\u0007" }""")]
    [InlineData("""{ "request": "SP2026 five nodes", "answers": { "Pool!": "x" } }""")]
    [InlineData("""{ "answers": {} }""")]
    public async Task Propose_Should_Return400_When_TheInputIsInvalid(string json)
    {
        var response = await AsWpf(Client()).PostAsync("/api/pipeline-assistant/propose",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Propose_Should_Return400_When_TheRequestIsTooLong()
    {
        var response = await Propose(AsWpf(Client()), new string('a', 501));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ── apply and undo ──────────────────────────────────────────────────

    [Fact]
    public async Task Apply_Should_Return403AndWriteNothing_When_DefaultModeWebClient()
    {
        var client = Client();
        var before = File.ReadAllText(_watchList);

        var response = await client.PostAsJsonAsync("/api/pipeline-assistant/apply", new { proposalId = await ProposalId(client) });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before, File.ReadAllText(_watchList));
    }

    [Theory]
    [InlineData("""{ "proposalId": "../x" }""", HttpStatusCode.BadRequest)]
    [InlineData("""{ }""", HttpStatusCode.BadRequest)]
    [InlineData("""{ "proposalId": "0123456789abcdef0123456789abcdef" }""", HttpStatusCode.NotFound)]
    public async Task Apply_Should_Reject_When_TheProposalIdIsBadOrUnknown(string json, HttpStatusCode expected)
    {
        var response = await AsWpf(Client()).PostAsync("/api/pipeline-assistant/apply",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task ApplyThenUndo_Should_AddAndRemoveThePipeline_When_CalledFromTheControllerApp()
    {
        var client = AsWpf(Client(Assistant()));
        var before = File.ReadAllText(_watchList);

        var apply = await client.PostAsJsonAsync("/api/pipeline-assistant/apply", new { proposalId = await ProposalId(client) });
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);
        Assert.Contains(Tag, File.ReadAllText(_watchList));
        using (var doc = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Applied", doc.RootElement.GetProperty("status").GetString());
            Assert.True(doc.RootElement.GetProperty("canUndo").GetBoolean());
        }

        var undo = await client.PostAsync("/api/pipeline-assistant/undo", null);
        var again = await client.PostAsync("/api/pipeline-assistant/undo", null);

        Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
        Assert.Equal(before, File.ReadAllText(_watchList));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(["pipeline-assistant-applied", "pipeline-assistant-undone"], _audit.Entries.Select(e => e.ReasonCode));
    }

    // ── standalone WebApi forwards to the controller ────────────────────

    [Theory]
    [InlineData("POST", "/api/pipeline-assistant/propose", true)]
    [InlineData("POST", "/api/pipeline-assistant/undo", true)]
    [InlineData("PUT", "/api/pipeline-assistant/apply", false)]
    public void ShouldForward_Should_MatchAssistantCalls(string method, string path, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;

        Assert.Equal(expected, PipelineBuilderForwardingMiddleware.ShouldForward(context.Request));
    }

    private sealed class StubCapabilityResolver(IReadOnlySet<string> capabilities) : TestController.Api.Security.IRemoteCapabilityResolver
    {
        public Task<IReadOnlySet<string>?> GetCapabilitiesAsync(string? authorizationHeader, CancellationToken ct)
            => Task.FromResult<IReadOnlySet<string>?>(capabilities);
    }

    private sealed class AllowAll : IAuthorizationService
    {
        public Task<AuthDecision> CanAsync(IUserContext user, Permission permission, string? resourceId = null, CancellationToken ct = default)
            => Task.FromResult(AuthDecision.Allow("test"));
    }

    private sealed class RecordingAudit : IAuditWriter
    {
        public List<AuditEntry> Entries { get; } = [];
        public void Enqueue(AuditEntry entry) { lock (Entries) Entries.Add(entry); }
    }
}
