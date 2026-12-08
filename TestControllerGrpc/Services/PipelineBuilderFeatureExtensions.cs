using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Core.PipelineBuilder;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Services;

/// <summary>
/// Registers the Pipeline Builder for the desktop container, following AddFirFeature().
/// </summary>
/// <remarks>
/// Lives in the desktop container because the data (Parameters folder, WatchList, fragments) is on this
/// machine. <see cref="ControllerWebApiHost"/> bridges <see cref="PipelineBuilderHost"/> into the
/// embedded API; the standalone WebApi forwards /api/pipeline-builder/* here.
/// </remarks>
public static class PipelineBuilderFeatureExtensions
{
    public const string ParametersRootKey = "PipelineBuilder:ParametersRoot";
    public const string RecipesRootKey = "PipelineBuilder:RecipesRoot";
    public const string TemplatesRootKey = "PipelineBuilder:TemplatesRoot";
    public const string TriggerRootKey = "PipelineBuilder:TriggerRoot";
    public const string FragmentDirKey = "PipelineBuilder:FragmentDir";

    public static IServiceCollection AddPipelineBuilderFeature(this IServiceCollection services)
    {
        services.TryAddSingleton<IBuilderAgentSource, DispatcherBuilderAgentSource>();

        services.TryAddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var logger = sp.GetRequiredService<IAppLogger>();

            var recipesRoot = Resolve(config, RecipesRootKey, BesideExe("pipelines", "recipes"));
            var templatesRoot = Resolve(config, TemplatesRootKey, BesideExe("pipelines", "templates"));
            var parametersRoot = Resolve(config, ParametersRootKey, Path.Combine(ControllerRoot(config), "Parameters"));
            var triggerRoot = Resolve(config, TriggerRootKey, @"C:\Triggers");

            // A team that drops in a malformed recipe should learn about it at startup, not when the
            // panel silently shows one fewer row.
            var recipes = new FolderRecipeSource(recipesRoot);
            foreach (var problem in recipes.GetRecipes().Problems)
                logger.Warn("PipelineBuilder", $"recipe rejected - {problem}");

            var templates = new FolderStageTemplateSource(templatesRoot);
            foreach (var problem in templates.GetTemplates().Problems)
                logger.Warn("PipelineBuilder", $"stage template rejected - {problem}");

            logger.Info("PipelineBuilder", $"recipes={recipesRoot} templates={templatesRoot} parameters={parametersRoot}");

            return new PipelineBuilderService(
                new DerivedTargetCatalog(parametersRoot),
                recipes,
                templates,
                sp.GetRequiredService<IAuthorizationService>(),
                sp.GetRequiredService<IAuditWriter>(),
                triggerRoot);
        });

        // One bundle for the panel and the embedded REST API, so both write to the same fragment folder.
        services.TryAddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            return new PipelineBuilderHost(
                sp.GetRequiredService<PipelineBuilderService>(),
                sp.GetRequiredService<IBuilderAgentSource>(),
                () => sp.GetRequiredService<IVocabularyMonitor>().CurrentConfig ?? new WatchListConfig(),
                Resolve(config, FragmentDirKey, Path.Combine(ControllerRoot(config), "PipelineFragments")));
        });

        // Transient: each open re-reads the catalogs, so a config dropped in since the last open shows up.
        services.TryAddTransient(sp =>
        {
            var host = sp.GetRequiredService<PipelineBuilderHost>();
            return new ViewModels.PipelineBuilder.PipelineBuilderViewModel(
                host.Builder,
                host.Agents,
                sp.GetRequiredService<CapabilityChecker>(),
                sp.GetRequiredService<CurrentUserHolder>(),
                host.LiveConfig,
                host.FragmentDir);
        });

        return services;
    }

    public const string AssistantKbRootKey = "PipelineAssistant:KbRoot";
    public const string AssistantLearnStoreKey = "PipelineAssistant:LearnStorePath";

    /// <summary>
    /// Registers <see cref="Core.PipelineAssistant.PipelineAssistantService"/>. A knowledge base that fails to load is
    /// logged and leaves the service unregistered (the API answers 404); the rest of the app is unaffected.
    /// </summary>
    public static IServiceCollection AddPipelineAssistantFeature(this IServiceCollection services)
    {
        services.TryAddSingleton<Core.PipelineAssistant.ILearnStore>(sp => new TestController.Persistence.PipelineAssistant.SqliteLearnStore(
            Resolve(sp.GetRequiredService<IConfiguration>(), AssistantLearnStoreKey,
                Path.Combine(TestController.Persistence.RunHistory.RunHistoryLocation.DefaultDataFolder, "pipeline-assistant.db"))));

        services.TryAddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var logger = sp.GetRequiredService<IAppLogger>();
            var watchList = config["VocabularyFile"];
            if (string.IsNullOrWhiteSpace(watchList))
            {
                logger.Warn("PipelineAssistant", "VocabularyFile is not set; the assistant is off.");
                return null!;
            }

            var kbRoot = Resolve(config, AssistantKbRootKey, BesideExe("pipelines", "kb"));
            Core.PipelineAssistant.KnowledgeBase kb;
            try
            {
                kb = Core.PipelineAssistant.KbLoader.Load(kbRoot);
            }
            catch (Core.PipelineAssistant.KbLoadException ex)
            {
                foreach (var error in ex.Errors) logger.Error("PipelineAssistant", $"knowledge base rejected - {error}");
                return null!;
            }

            var parametersRoot = Resolve(config, ParametersRootKey, Path.Combine(ControllerRoot(config), "Parameters"));
            var monitor = sp.GetRequiredService<IVocabularyMonitor>();
            foreach (var finding in Core.PipelineAssistant.KbLiveCheck.Run(kb,
                         (monitor.CurrentConfig ?? new WatchListConfig()).Templates.Select(t => t.ID), parametersRoot))
                logger.Warn("PipelineAssistant", finding);
            logger.Info("PipelineAssistant", $"kb={kbRoot} parameters={parametersRoot} watchlist={watchList}");

            var service = new Core.PipelineAssistant.PipelineAssistantService(
                kb,
                () => monitor.CurrentConfig ?? new WatchListConfig(),
                watchList,
                parametersRoot,
                sp.GetRequiredService<Core.PipelineAssistant.ILearnStore>(),
                sp.GetRequiredService<IAuthorizationService>(),
                sp.GetRequiredService<IAuditWriter>());

            // first-run pass rate; SQLite write kept off the run-completion path
            if (sp.GetService<ExecutionSessionManager>() is { } sessions)
                sessions.SessionArchived += run => Task.Run(() =>
                {
                    try { service.OnRunArchived(run); }
                    catch (Exception ex) { logger.Warn("PipelineAssistant", $"first-run record failed: {ex.Message}"); }
                });
            return service;
        });

        return services;
    }

    private static string Resolve(IConfiguration config, string key, string fallback)
        => config[key] is { Length: > 0 } value ? value : fallback;

    private static string BesideExe(params string[] parts)
        => Path.Combine([AppContext.BaseDirectory, .. parts]);

    /// <summary>
    /// Derived from the WatchList location rather than configured separately - the controller keeps
    /// its configs beside it, and a second setting would be a second thing to get wrong.
    /// </summary>
    private static string ControllerRoot(IConfiguration config)
    {
        var vocabulary = config["VocabularyFile"];
        if (string.IsNullOrWhiteSpace(vocabulary)) return AppContext.BaseDirectory;

        return Path.GetDirectoryName(vocabulary) is { Length: > 0 } dir ? dir : AppContext.BaseDirectory;
    }
}
