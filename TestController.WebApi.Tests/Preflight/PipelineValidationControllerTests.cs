using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TestController.Api.Controllers;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestController.WebApi.Tests.Preflight;

/// <summary>The WPF-embedded host's side of GET /api/pipelines/validate (the standalone host excludes this controller).</summary>
public sealed class PipelineValidationControllerTests
{
    private sealed class Monitor(WatchListConfig? config) : IVocabularyMonitor
    {
#pragma warning disable CS0067
        public event Action<WatchListConfig>? ConfigReloaded;
#pragma warning restore CS0067
        public WatchListConfig? CurrentConfig => config;
        public WatchListConfig StartMonitoring(string filePath) => config!;
        public void SuppressNextReload() { }
        public void Dispose() { }
    }

    private sealed class SilentLogger : IAppLogger
    {
#pragma warning disable CS0067
        public event Action<AppLogEntry>? EntryAdded;
#pragma warning restore CS0067
        public void Log(LogLevel level, string category, string message, Exception? ex = null) { }
        public void Log(LogLevel level, string category, string message, string? correlationId, long elapsedMs = 0, Exception? ex = null) { }
        public void LogStructured(LogLevel level, string category, string message, string? agent = null, string? runId = null,
            string? pipeline = null, string? action = null, long elapsedMs = 0, Exception? ex = null) { }
        public void Info(string category, string message) { }
        public void Warn(string category, string message) { }
        public void Error(string category, string message, Exception? ex = null) { }
        public IReadOnlyList<AppLogEntry> GetRecentEntries(int count = 500) => [];
    }

    private static PipelineValidationController Controller(WatchListConfig? config) => new(new Monitor(config), new SilentLogger())
    {
        // No RBAC options registered = Default mode, as on a fresh controller.
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider(),
            },
        },
    };

    private static WatchListConfig TwoPipelines() => new()
    {
        WatchItems =
        [
            new WatchItemConfig { Tag = "A", Path = @"C:\T\A", Filter = "a.txt" },
            new WatchItemConfig { Tag = "B", Path = @"C:\T\A", Filter = "a.txt" }, // same trigger: both FAIL
        ],
    };

    [Fact]
    public async Task Validate_Should_ReturnEveryPipeline_When_WatchListIsLoaded()
    {
        var result = Assert.IsType<OkObjectResult>(await Controller(TwoPipelines()).Validate(null, CancellationToken.None));

        var json = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);
        Assert.Equal(2, json.GetProperty("pipelines").GetArrayLength());
        Assert.Equal(2, json.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task Validate_Should_ReturnServiceUnavailable_When_WatchListIsNotLoaded()
    {
        var result = Assert.IsType<ObjectResult>(await Controller(null).Validate("quick", CancellationToken.None));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
    }

    [Fact]
    public async Task Validate_Should_ReturnBadRequest_When_ModeIsUnknown()
    {
        var result = Assert.IsType<ObjectResult>(await Controller(TwoPipelines()).Validate("deep", CancellationToken.None));

        Assert.Equal(StatusCodes.Status400BadRequest, result.StatusCode);
    }
}
