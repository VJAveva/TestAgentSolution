using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TestController.Api.Security;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Services;

namespace TestController.WebApi.Tests.Preflight;

/// <summary>GET /api/pipelines/validate on the standalone host: same result as Core, no secrets, gated by RBAC.</summary>
public sealed class PipelineValidationEndpointTests : IClassFixture<TestWebAppFactory>
{
    private const string Secret = "hunter2xyz";
    private readonly TestWebAppFactory _factory;
    private readonly HttpClient _client;

    public PipelineValidationEndpointTests(TestWebAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient(); // builds the host, which writes the default WatchList we replace below

        var parameters = Path.Combine(factory.TempDir, "SP2026-pipeline-config.json");
        File.WriteAllText(parameters, $$"""
            {
              "global": { "_ReleaseName": "SP2026", "_BuildNumber": "OAK_SP2026_1", "_DropLocation": "\\\\share\\SP2026", "_VCloudPassword": "{{Secret}}" },
              "profiles": { "Sanity": { "_Agent1": "jvgr1" } },
              "pipelines": {}
            }
            """);
        File.WriteAllText(factory.WatchListFilePath, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <WatchList>
              <WatchItem Tag="SP2026-Ready" Path="C:\Triggers\A" Filter="a.txt">
                <Event Type="Renamed" ExecutionType="Sequential">
                  <Initialize Tag="Init" ParameterFile="{parameters}" Profile="Sanity" />
                  <Action Tag="Revert" Type="RunRemoteCommand" AgentName="[_Agent1]" Command="revert.bat" Parameters="[_DropLocation] [_VCloudPassword]" />
                </Event>
              </WatchItem>
              <WatchItem Tag="SP2026-Blocked" Path="C:\Triggers\B" Filter="b.txt">
                <Event Type="Renamed" ExecutionType="Sequential">
                  <Initialize Tag="Init" ParameterFile="{parameters}" Profile="Sanity" />
                  <Action Tag="Install patch" Type="RunRemoteCommand" AgentName="[_Agent1]" Command="patch.bat" Parameters="[_PatchDropLocation]" />
                </Event>
              </WatchItem>
            </WatchList>
            """);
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
                services.AddSingleton<IRemoteCapabilityResolver>(
                    new StubCapabilityResolver(capabilities.ToHashSet(StringComparer.Ordinal)));
            });
        }).CreateClient();

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    [Fact]
    public async Task Validate_Should_ReturnTheCoreResult_When_GivenTheSameWatchList()
    {
        var expected = new PipelineValidator().ValidateAll(WatchListXmlParser.Load(_factory.WatchListFilePath));

        var json = await Json(await _client.GetAsync("/api/pipelines/validate"));

        Assert.Equal("Quick", json.GetProperty("mode").GetString());
        Assert.Equal(expected.Summary, json.GetProperty("summary").GetString());
        Assert.Equal(expected.ExitCode, json.GetProperty("exitCode").GetInt32());
        var rows = json.GetProperty("pipelines").EnumerateArray().ToList();
        Assert.Equal(expected.Pipelines.Select(p => (p.Tag, p.Status.ToString())),
            rows.Select(r => (r.GetProperty("tag").GetString()!, r.GetProperty("status").GetString()!)));
        Assert.Equal(expected.Pipelines.SelectMany(p => p.Problems).Select(p => p.Message),
            rows.SelectMany(r => r.GetProperty("problems").EnumerateArray()).Select(p => p.GetProperty("message").GetString()));

        // The sample really exercises both outcomes.
        Assert.Equal("Ok", rows[0].GetProperty("status").GetString());
        Assert.Equal("Fail", rows[1].GetProperty("status").GetString());
        Assert.Contains(rows[1].GetProperty("problems").EnumerateArray(),
            p => p.GetProperty("message").GetString()!.Contains("[_PatchDropLocation]"));
    }

    [Fact]
    public async Task Validate_Should_NeverReturnASecret_When_APipelineUsesOne()
    {
        var response = await _client.GetAsync("/api/pipelines/validate");
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.IsSuccessStatusCode, body);
        Assert.DoesNotContain(Secret, body);
        var token = JsonDocument.Parse(body).RootElement.GetProperty("pipelines")[0].GetProperty("tokens")
            .EnumerateArray().Single(t => t.GetProperty("token").GetString() == "_VCloudPassword");
        Assert.Equal(SecurityRedactor.Redacted, token.GetProperty("value").GetString());
    }

    [Fact]
    public async Task Validate_Should_ReturnBadRequest_When_ModeIsUnknown()
    {
        var response = await _client.GetAsync("/api/pipelines/validate?mode=deep");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Validate_Should_RunQuickChecksOnly_When_StandaloneHostIsAskedForFull()
    {
        var json = await Json(await _client.GetAsync("/api/pipelines/validate?mode=full"));

        // Default mode fails open; standalone has no live pre-flight, and says so rather than pretending.
        Assert.Equal("Quick", json.GetProperty("mode").GetString());
        Assert.Contains(json.GetProperty("notes").EnumerateArray(), n => n.GetString()!.Contains("Live checks are not available"));
    }

    [Fact]
    public async Task Validate_Should_ReturnForbidden_When_CallerCannotViewPipelines()
    {
        var response = await SecuredClient("Report_View").GetAsync("/api/pipelines/validate");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Validate_Should_ReturnForbidden_When_FullIsAskedWithoutTriggerPermission()
    {
        var client = SecuredClient("Pipeline_View");

        var full = await client.GetAsync("/api/pipelines/validate?mode=full");
        var quick = await client.GetAsync("/api/pipelines/validate?mode=quick");

        Assert.Equal(HttpStatusCode.Forbidden, full.StatusCode);
        Assert.Contains("Pipeline_Trigger", await full.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, quick.StatusCode);
    }

    [Fact]
    public async Task Validate_Should_AllowFull_When_CallerHasTriggerPermission()
    {
        var response = await SecuredClient("Pipeline_View", "Pipeline_Trigger").GetAsync("/api/pipelines/validate?mode=full");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
