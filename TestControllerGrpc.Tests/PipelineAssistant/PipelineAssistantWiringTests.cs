using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Core.PipelineAssistant;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.PipelineAssistant;

/// <summary>Container resolution of the assistant in the controller app, and the fail-soft paths.</summary>
public sealed class PipelineAssistantWiringTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pa-wire-" + Guid.NewGuid().ToString("N")[..8]);

    public PipelineAssistantWiringTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private ServiceProvider Container(string? watchList, string kbRoot, RecordingLogger logger)
    {
        var settings = new Dictionary<string, string?>
        {
            [PipelineBuilderFeatureExtensions.AssistantKbRootKey] = kbRoot,
            [PipelineBuilderFeatureExtensions.AssistantLearnStoreKey] = Path.Combine(_root, "learn.db"),
            [PipelineBuilderFeatureExtensions.ParametersRootKey] = Path.Combine(_root, "Parameters"),
            ["VocabularyFile"] = watchList,
        };
        var monitor = new Mock<IVocabularyMonitor>();
        monitor.SetupGet(m => m.CurrentConfig).Returns(new WatchListConfig());

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddSingleton<IAppLogger>(logger);
        services.AddSingleton(new Mock<IAuthorizationService>().Object);
        services.AddSingleton(new Mock<IAuditWriter>().Object);
        services.AddSingleton(monitor.Object);
        services.AddPipelineAssistantFeature();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void AddPipelineAssistantFeature_Should_ResolveTheService_When_TheShippedKnowledgeBaseLoads()
    {
        var logger = new RecordingLogger();
        using var provider = Container(Path.Combine(_root, "WatchList.xml"), Repo.KbFolder, logger);

        Assert.NotNull(provider.GetService<PipelineAssistantService>());
        Assert.Empty(logger.Errors);
    }

    [Fact]
    public void AddPipelineAssistantFeature_Should_LeaveTheServiceOutAndLog_When_TheKnowledgeBaseIsMissing()
    {
        var logger = new RecordingLogger();
        using var provider = Container(Path.Combine(_root, "WatchList.xml"), Path.Combine(_root, "no-kb"), logger);

        Assert.Null(provider.GetService<PipelineAssistantService>());
        Assert.NotEmpty(logger.Errors);
    }

    [Fact]
    public void AddPipelineAssistantFeature_Should_LeaveTheServiceOut_When_NoWatchListIsConfigured()
    {
        using var provider = Container(null, Repo.KbFolder, new RecordingLogger());

        Assert.Null(provider.GetService<PipelineAssistantService>());
    }

    internal sealed class RecordingLogger : IAppLogger
    {
        public List<string> Errors { get; } = [];
        public event Action<AppLogEntry>? EntryAdded { add { } remove { } }
        public void Log(Microsoft.Extensions.Logging.LogLevel level, string category, string message, Exception? ex = null) { }
        public void Log(Microsoft.Extensions.Logging.LogLevel level, string category, string message,
            string? correlationId, long elapsedMs = 0, Exception? ex = null) { }
        public void LogStructured(Microsoft.Extensions.Logging.LogLevel level, string category, string message,
            string? agent = null, string? runId = null, string? pipeline = null,
            string? action = null, long elapsedMs = 0, Exception? ex = null) { }
        public void Info(string category, string message) { }
        public void Warn(string category, string message) { }
        public void Error(string category, string message, Exception? ex = null) => Errors.Add(message);
        public IReadOnlyList<AppLogEntry> GetRecentEntries(int count = 500) => [];
    }
}
