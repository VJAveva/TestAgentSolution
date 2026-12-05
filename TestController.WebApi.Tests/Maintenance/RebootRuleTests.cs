using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using TestController.Api.Controllers;
using TestController.WebApi.Services;
using TestControllerGrpc.Core.Maintenance;
using TestControllerGrpc.Services;

namespace TestController.WebApi.Tests.Maintenance;

public sealed class RebootRuleTests
{
    private static NodeMaintenanceEventDto Reboot(string node) => new()
    {
        NodeId = node,
        Kind = MaintenanceEventKind.RebootRequired,
        Source = MaintenanceEventSource.RegistryPoll,
        Status = new WindowsUpdateStatusDto { RebootRequired = true, ScanStatus = UpdateScanStatus.Ok, PendingCount = 0 },
    };

    private sealed class Harness
    {
        public NodeUpdateStatusStore Updates { get; } = new();
        public AgentLockManager Locks { get; } = new();
        public HashSet<string> Offline { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Rebooted { get; } = [];

        public MaintenanceController Controller()
        {
            var service = Fake<IFleetMaintenanceService>.Create((m, args) =>
            {
                if (m.Name != nameof(IFleetMaintenanceService.StartRebootAsync)) return null;
                Rebooted.Add(((RebootRequest)args![0]!).NodeId);
                return Task.FromResult(Guid.NewGuid());
            });
            var agents = Fake<IAgentGrpcDispatcher>.Create((m, args) =>
                m.Name == nameof(IAgentGrpcDispatcher.GetAgentHealth)
                    ? new AgentHealthState { AgentName = (string)args![0]!, IsHealthy = !Offline.Contains((string)args[0]!) }
                    : null);
            return new MaintenanceController(service, updates: Updates, agents: agents, locks: Locks)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };
        }
    }

    private static JsonElement Json(IActionResult result) =>
        JsonSerializer.SerializeToElement(((ObjectResult)result).Value);

    [Fact]
    public async Task RebootReady_Should_SkipHeldAndOfflineAgentsWithTheirReason_When_TheyNeedARestart()
    {
        var h = new Harness();
        foreach (var node in new[] { "READY1", "HELD1", "OFF1" }) h.Updates.Apply(Reboot(node));
        h.Locks.TryLockAgents(["HELD1"], "s1", "SP2026 Sanity", "user", "WPF");
        h.Offline.Add("OFF1");

        var body = Json(await h.Controller().RebootReady(CancellationToken.None));

        Assert.Equal(["READY1"], h.Rebooted);
        Assert.Equal(["READY1"], body.GetProperty("queued").EnumerateArray().Select(e => e.GetString()));
        var skipped = body.GetProperty("skipped").EnumerateArray()
            .ToDictionary(e => e.GetProperty("nodeId").GetString()!, e => e.GetProperty("reason").GetString());
        Assert.Equal("Busy: pipeline SP2026 Sanity holds this agent", skipped["HELD1"]);
        Assert.Equal("Agent is offline", skipped["OFF1"]);
    }

    [Fact]
    public async Task Reboot_Should_RefuseWithTheReason_When_APipelineHoldsTheAgent()
    {
        var h = new Harness();
        h.Updates.Apply(Reboot("HELD1"));
        h.Locks.TryLockAgents(["HELD1"], "s1", "SP2026 Sanity", "user", "WPF");

        var result = await h.Controller().Reboot(new("HELD1", null, null, null), CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("Busy: pipeline SP2026 Sanity holds this agent", Json(conflict).GetProperty("reason").GetString());
        Assert.Empty(h.Rebooted);
    }

    [Fact]
    public async Task Reboot_Should_RefuseWithTheReason_When_TheAgentIsOffline()
    {
        var h = new Harness();
        h.Updates.Apply(Reboot("OFF1"));
        h.Offline.Add("OFF1");

        var result = await h.Controller().Reboot(new("OFF1", null, null, null), CancellationToken.None);

        Assert.Equal("Agent is offline", Json(Assert.IsType<ConflictObjectResult>(result)).GetProperty("reason").GetString());
        Assert.Empty(h.Rebooted);
    }

    // ── Forwarding from the IIS host ─────────────────────────────────

    private sealed class FakeController(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public HttpRequestMessage? Seen { get; private set; }
        public string? SeenBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen = request;
            SeenBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return answer(request);
        }
    }

    private static async Task<(int Status, string Body)> Invoke(HttpMessageHandler handler, string method, string path)
    {
        var proxy = new ControllerProxyService("http://controller:5200", handler, NullLogger<ControllerProxyService>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Headers.Authorization = "Bearer abc";
        context.Response.Body = new MemoryStream();
        var nextCalled = false;

        await new MaintenanceForwardingMiddleware(_ => { nextCalled = true; return Task.CompletedTask; })
            .InvokeAsync(context, proxy, Fake<IAppLogger>.Create((_, _) => null));

        Assert.False(nextCalled);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task Forward_Should_ReturnTheControllersAnswer_When_RebootReadyIsCalledOnTheIisHost()
    {
        const string controllerJson = "{\"queued\":[\"READY1\"],\"skipped\":[{\"nodeId\":\"HELD1\",\"reason\":\"Busy: pipeline X holds this agent\"}]}";
        var fake = new FakeController(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(controllerJson, Encoding.UTF8, "application/json"),
        });

        var (status, body) = await Invoke(fake, "POST", "/api/maintenance/updates/reboot-ready");

        Assert.Equal(200, status);
        Assert.Equal(controllerJson, body);
        Assert.Equal(HttpMethod.Post, fake.Seen!.Method);
        Assert.Equal("http://controller:5200/api/maintenance/updates/reboot-ready", fake.Seen.RequestUri!.ToString());
        Assert.Equal("Bearer abc", fake.Seen.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Forward_Should_ReturnAPlainMessage_When_TheControllerIsUnreachable()
    {
        var fake = new FakeController(_ => throw new HttpRequestException("No connection could be made"));

        var (status, body) = await Invoke(fake, "GET", "/api/maintenance/updates");

        Assert.Equal(502, status);
        Assert.Contains("controller-unreachable", body);
        Assert.Contains("not reachable", body);
    }

    [Theory]
    [InlineData("/api/maintenance/updates", true)]
    [InlineData("/API/Maintenance/reboot", true)]
    [InlineData("/api/maintenance", true)]
    [InlineData("/api/maintenancex", false)]
    [InlineData("/api/execution/sessions", false)]
    public void ShouldForward_Should_MatchOnlyTheMaintenanceRoutes_When_Asked(string path, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        Assert.Equal(expected, MaintenanceForwardingMiddleware.ShouldForward(context.Request));
    }
}

/// <summary>Interface stand-in that answers every call through one function; unhandled calls return null.</summary>
public class Fake<T> : DispatchProxy where T : class
{
    private Func<MethodInfo, object?[]?, object?> _handler = (_, _) => null;

    public static T Create(Func<MethodInfo, object?[]?, object?> handler)
    {
        var proxy = Create<T, Fake<T>>();
        ((Fake<T>)(object)proxy)._handler = handler;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _handler(targetMethod!, args);
}
