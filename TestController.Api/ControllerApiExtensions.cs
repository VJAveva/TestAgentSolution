using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TestController.Api.Hubs;
using TestController.Api.Middleware;
using TestController.Api.Services;
using TestControllerGrpc.Ado;
using TestControllerGrpc.Services;

namespace TestController.Api;

/// <summary>
/// Extension methods for registering the shared API layer into any host
/// (WPF-hosted Kestrel or standalone WebApi).
/// </summary>
public static class ControllerApiExtensions
{
    /// <summary>
    /// Registers the shared API controllers, SignalR hub services, and unified
    /// real-time notifier into the DI container. Call this from both the WPF host
    /// and the standalone WebApi.
    /// Returns the IMvcBuilder so callers can chain .AddJsonOptions() etc.
    /// </summary>
    public static IMvcBuilder AddControllerApi(this IServiceCollection services)
    {
        // AgentLockManager: only register if not already provided by the host (WPF bridges its own instance)
        if (!services.Any(d => d.ServiceType == typeof(AgentLockManager)))
        {
            var lockFilePath = Path.Combine(AppLogger.DefaultLogDirectory, "agent-locks.json");
            services.AddSingleton(new AgentLockManager(lockFilePath));
        }

        // ControllerTimeoutOptions: bind from "Controller:Timeouts" so all gRPC channel and
        // recovery timeouts are configurable per-environment. Without this the dispatchers and
        // channel factories silently fall back to code defaults. TryAdd so a host can override.
        services.TryAddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var opts = new ControllerTimeoutOptions();
            cfg.GetSection(ControllerTimeoutOptions.SectionName).Bind(opts);
            return opts;
        });

        services.AddSingleton<CachedBuildResultsProvider>();
        services.AddSingleton<FailurePatternAnalyzer>();
        services.AddSingleton<ExecutionLogCorrelator>();
        services.AddSingleton<SignalRNotifier>();
        services.AddSingleton<IRealtimeNotifier>(sp => sp.GetRequiredService<SignalRNotifier>());

        // Regression tab / CIRP (docs/features/AzureIntegration): real Azure DevOps ingest when
        // Ado:Enabled=true, otherwise falls back to the mock provider. TryAdd so a host can
        // override without touching this registration.
        services.AddAdoRegressionIngest();
        // xlsx report builder lives in TestController.Reporting so ClosedXML stays out of Core/agent.
        TestControllerGrpc.Ado.Reporting.ReportingServiceCollectionExtensions.AddChurnXlsxReporting(services);
        services.TryAddSingleton<IRegressionDataProvider, MockRegressionDataProvider>();

        // First Information Report: rule packs, workbook resolution and the <Test>.fir.json cache.
        services.AddFirFeature();

        // Run timeline. Only the WPF controller keeps duration history; it bridges its estimator in before this call.
        services.TryAddSingleton<TestControllerGrpc.Core.Timeline.IDurationEstimator, TestControllerGrpc.Core.Timeline.UnavailableDurationEstimator>();
        services.TryAddSingleton<TestControllerGrpc.Core.Timeline.RunTimelineService>();

        // Lock recovery options: defaults are fine, hosts can override via Configure<LockRecoveryOptions>()
        services.TryAddSingleton(Microsoft.Extensions.Options.Options.Create(new LockRecoveryOptions()));

        // Lock recovery: validates persisted locks against agent state on startup
        services.AddHostedService<LockRecoveryService>();

        // Agent liveness options: bind from "Controller:AgentLiveness" so the probe
        // interval is configurable per-environment; defaults are sensible.
        services.TryAddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var opts = new AgentLivenessOptions();
            cfg.GetSection(AgentLivenessOptions.SectionName).Bind(opts);
            return Microsoft.Extensions.Options.Options.Create(opts);
        });

        // Agent liveness: actively probes idle agents so the fleet screen turns red
        // within seconds of an agent dying, before a run hangs on it.
        services.AddHostedService<AgentLivenessMonitor>();
        services.AddHostedService<MaintenanceHubBridge>();
        services.AddHostedService<FleetUpdateHubBridge>();

        // Add controllers from the shared assembly
        return services.AddControllers()
            .AddApplicationPart(typeof(ControllerApiExtensions).Assembly);
    }

    /// <summary>
    /// Maps shared API controllers and the single SignalR hub, then starts the notifier.
    /// Call this after building the WebApplication.
    /// </summary>
    public static WebApplication UseControllerApi(this WebApplication app, string hubPath = "/hubs/controller")
    {
        // Request correlation + logging middleware - must be before controllers
        app.UseMiddleware<RequestLoggingMiddleware>();

        app.MapControllers();
        app.MapHub<ControllerHub>(hubPath);

        // Start the unified notifier to wire up service events ? SignalR broadcasts
        var notifier = app.Services.GetRequiredService<SignalRNotifier>();
        notifier.Start();

        return app;
    }
}
