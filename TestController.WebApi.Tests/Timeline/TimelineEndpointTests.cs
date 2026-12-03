using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TestController.Api.Controllers;
using TestController.Api.Security;
using TestControllerGrpc.Core.Timeline;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestController.WebApi.Tests.Timeline;

/// <summary>
/// GET /api/execution/timeline/runs and /api/execution/sessions/{id}/timeline. The standalone host (no controller to
/// proxy to) answers for its own runs with every estimate unavailable; the WPF host serves TimelineController.
/// </summary>
public sealed class TimelineEndpointTests : IClassFixture<TestWebAppFactory>
{
    private readonly TestWebAppFactory _factory;
    private readonly HttpClient _client;

    public TimelineEndpointTests(TestWebAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private sealed class StubCapabilityResolver(IReadOnlySet<string> capabilities) : IRemoteCapabilityResolver
    {
        public Task<IReadOnlySet<string>?> GetCapabilitiesAsync(string? authorizationHeader, CancellationToken ct)
            => Task.FromResult<IReadOnlySet<string>?>(capabilities);
    }

    private HttpClient SecuredClient(params string[] capabilities) =>
        _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RBAC:Enabled", "true");
            builder.ConfigureTestServices(services =>
            {
                foreach (var d in services.Where(s => s.ServiceType == typeof(IRemoteCapabilityResolver)).ToList())
                    services.Remove(d);
                services.AddSingleton<IRemoteCapabilityResolver>(new StubCapabilityResolver(capabilities.ToHashSet(StringComparer.Ordinal)));
            });
        }).CreateClient();

    private string StartRun(ExecutionSessionManager sessions)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var step = new ActionConfig { Tag = "Install build", Type = ActionType.RunRemoteCommand, AgentName = "warmgr", Command = "cmd" };
        var session = sessions.BeginSession("TL-Pipeline", "Renamed", new(), [step], id);
        sessions.BeginAction(id, new ActionExecutionResult
        {
            ActionTag = step.Tag, AgentName = "warmgr", NodeId = step.NodeId, OriginalNode = step, StartedUtc = DateTime.UtcNow.AddMinutes(-3),
        });
        return session.SessionId;
    }

    [Fact]
    public async Task Timeline_Should_ReturnTheRunWithEstimatesUnavailable_When_TheHostIsStandalone()
    {
        var id = StartRun(_factory.Services.GetRequiredService<ExecutionSessionManager>());

        var response = await _client.GetAsync($"/api/execution/sessions/{id}/timeline");
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        var json = JsonDocument.Parse(body).RootElement;
        Assert.False(json.GetProperty("estimatesAvailable").GetBoolean());
        Assert.Equal("TL-Pipeline", json.GetProperty("header").GetProperty("pipeline").GetString());
        var bar = json.GetProperty("bars").EnumerateArray().Single();
        Assert.Equal(("Running", "Unavailable", "warmgr"),
            (bar.GetProperty("kind").GetString(), bar.GetProperty("estimateSource").GetString(), bar.GetProperty("agent").GetString()));
    }

    [Fact]
    public async Task Runs_Should_ListARunningRun_When_OneIsActive()
    {
        var id = StartRun(_factory.Services.GetRequiredService<ExecutionSessionManager>());

        var json = JsonDocument.Parse(await _client.GetStringAsync("/api/execution/timeline/runs")).RootElement;

        var run = json.EnumerateArray().First(r => r.GetProperty("sessionId").GetString() == id);
        Assert.True(run.GetProperty("isRunning").GetBoolean());
    }

    [Fact]
    public async Task Timeline_Should_ReturnNotFound_When_TheRunIsUnknown()
    {
        var response = await _client.GetAsync("/api/execution/sessions/nosuchrun01/timeline");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task FailureAnalysis_Should_ReturnTheRootCauseAndVerdict_When_AStepFailed()
    {
        var sessions = _factory.Services.GetRequiredService<ExecutionSessionManager>();
        var id = Guid.NewGuid().ToString("N")[..12];
        var step = new ActionConfig { Tag = "Install build", Type = ActionType.RunRemoteCommand, AgentName = "jvgr1", Command = "cmd" };
        sessions.BeginSession("FA-Pipeline", "Renamed", new(), [step], id);
        sessions.RecordResult(id, new ActionExecutionResult
        {
            ActionTag = step.Tag, AgentName = "jvgr1", NodeId = step.NodeId, OriginalNode = step,
            StartedUtc = DateTime.UtcNow.AddMinutes(-5), Duration = TimeSpan.FromMinutes(4),
            Outcome = ActionOutcome.Failed, ExitCode = 1603, ErrorMessage = "[FAIL] msiexec returned 1603",
        });

        var response = await _client.GetAsync($"/api/execution/sessions/{id}/failure-analysis");
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        var json = JsonDocument.Parse(body).RootElement;
        Assert.True(json.GetProperty("hasFailures").GetBoolean());
        var analysis = json.GetProperty("analysis");
        Assert.Equal("Install build failed on jvgr1 (exit 1603).", analysis.GetProperty("verdict").GetString());
        var root = analysis.GetProperty("rootCauses")[0].GetProperty("step");
        Assert.Equal("[FAIL] msiexec returned 1603", root.GetProperty("errorLines")[0].GetString());
    }

    [Fact]
    public async Task FailureAnalysis_Should_SayNoFailures_When_NothingFailed()
    {
        var id = StartRun(_factory.Services.GetRequiredService<ExecutionSessionManager>());

        var json = JsonDocument.Parse(await _client.GetStringAsync($"/api/execution/sessions/{id}/failure-analysis")).RootElement;

        Assert.False(json.GetProperty("hasFailures").GetBoolean());
    }

    [Fact]
    public async Task FailureAnalysis_Should_ReturnNotFound_When_TheRunIsUnknown()
    {
        var response = await _client.GetAsync("/api/execution/sessions/nosuchrun01/failure-analysis");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Timeline_Should_ReturnBadRequest_When_TheSessionIdIsMalformed()
    {
        var response = await _client.GetAsync("/api/execution/sessions/bad!id/timeline");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Runs_Should_ReturnForbidden_When_CallerCannotViewPipelines()
    {
        var response = await SecuredClient("Report_View").GetAsync("/api/execution/timeline/runs");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Timeline_Should_ReturnForbidden_When_CallerCannotViewPipelines()
    {
        var response = await SecuredClient("Report_View").GetAsync("/api/execution/sessions/anyrun01/timeline");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Runs_Should_Answer_When_CallerCanViewPipelines()
    {
        var response = await SecuredClient("Pipeline_View").GetAsync("/api/execution/timeline/runs");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Timeline_Should_ForwardToTheController_When_OneIsConfigured()
    {
        // Nothing listens on port 1: a forwarded request fails as 502, a local answer would be 404.
        var client = _factory.WithWebHostBuilder(b => b.UseSetting("ControllerProxyUrl", "http://127.0.0.1:1")).CreateClient();

        var runs = await client.GetAsync("/api/execution/timeline/runs");
        var one = await client.GetAsync("/api/execution/sessions/nosuchrun01/timeline");

        Assert.Equal((HttpStatusCode.BadGateway, HttpStatusCode.BadGateway), (runs.StatusCode, one.StatusCode));
    }

    // ---- WPF-embedded host: TimelineController (excluded on the standalone host) ----

    private static TimelineController Controller(ExecutionSessionManager sessions, IDurationEstimator estimator) =>
        new(new RunTimelineService(sessions, estimator))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider(),
                },
            },
        };

    private sealed class FixedEstimator(IReadOnlyList<ActionDurationSample> samples) : IDurationEstimator
    {
        public Task<DurationEstimator> ForPipelineAsync(string pipeline, CancellationToken ct) => Task.FromResult(new DurationEstimator(samples));
    }

    [Fact]
    public async Task Controller_Should_UseTheHistory_When_TheWpfHostServesTheTimeline()
    {
        var sessions = new ExecutionSessionManager();
        var id = StartRun(sessions);
        var estimator = new FixedEstimator([new("old", "TL-Pipeline", "", "Install build", 1, "warmgr", DateTime.UtcNow.AddDays(-1), 1200, 0, null)]);

        var result = Assert.IsType<OkObjectResult>(await Controller(sessions, estimator).Get(id, CancellationToken.None));

        var model = Assert.IsType<RunTimeline>(result.Value);
        Assert.True(model.EstimatesAvailable);
        Assert.Equal((1200d, EstimateSource.SameAgent), (model.Bars.Single().ExpectedSeconds!.Value, model.Bars.Single().EstimateSource));
    }

    [Fact]
    public async Task Controller_Should_ReturnNotFoundAndBadRequest_When_TheIdIsUnknownOrMalformed()
    {
        var controller = Controller(new ExecutionSessionManager(), new UnavailableDurationEstimator());

        var missing = Assert.IsType<ObjectResult>(await controller.Get("nosuchrun01", CancellationToken.None));
        var malformed = Assert.IsType<ObjectResult>(await controller.Get("bad!id", CancellationToken.None));

        Assert.Equal((404, 400), (missing.StatusCode, malformed.StatusCode));
    }
}
