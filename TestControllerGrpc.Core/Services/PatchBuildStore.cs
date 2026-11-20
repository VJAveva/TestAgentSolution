using TestControllerGrpc.Models;

namespace TestControllerGrpc.Services;

/// <summary>One selected patch as shown in Node Properties.</summary>
public sealed record PatchRow(int Index, string Folder, string Installer, string Release, bool ReleaseMatches, string Source)
{
    public string Display =>
        $"{Index}. {Folder} - {(Installer.Length == 0 ? "no installer found" : Installer)}"
        + (Release.Length == 0 ? "" : ReleaseMatches ? $" ({Release})" : $" ({Release} - DIFFERENT RELEASE)")
        + $" - from {Source}";
}

/// <summary>Outcome of a patch save: what changed and which pipelines were left alone.</summary>
public sealed record PatchSaveResult(bool Saved, string Message, IReadOnlyList<string> NotChanged);

/// <summary>
/// Reads and writes a pipeline's patch selection (<see cref="PatchKeys.Builds"/>). Touches only the patch key, so
/// Browse Patch can never change the product build and Browse Build can never change the patch.
/// </summary>
public static class PatchBuildStore
{
    /// <summary>
    /// The list value for the folders picked in Browse Patch: folder names when they sit directly under the base
    /// path, full paths otherwise. Sorted by name so P01 comes before P02 whatever order the dialog returned.
    /// </summary>
    public static string ListFor(IEnumerable<string> selectedFolders, string basePath)
    {
        var root = basePath.TrimEnd('\\', '/');
        return string.Join(";", selectedFolders
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f.TrimEnd('\\', '/'))
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .Select(f => root.Length > 0 && string.Equals(Path.GetDirectoryName(f), root, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(f)
                : f));
    }

    /// <summary>
    /// Release named by a patch installer: <c>SP2023R2SP2_Patch01.exe</c> -> <c>SP2023R2SP2</c>. Empty when the name
    /// does not follow the <c>&lt;Release&gt;_PatchNN.exe</c> shape.
    /// </summary>
    public static string ReleaseOfInstaller(string installer)
    {
        var at = installer.IndexOf("_Patch", StringComparison.OrdinalIgnoreCase);
        return at > 0 ? installer[..at] : "";
    }

    /// <summary>Writes the list to this pipeline's own entry in every layered config its Initialize nodes use.</summary>
    public static PatchSaveResult SaveToPipeline(WatchItemConfig wi, string patchBuilds)
    {
        var files = ParameterResolver.CollectInitializeNodes(wi)
            .Select(i => i.ParameterFile)
            .Where(ParameterResolver.IsLayeredConfig)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (files.Count == 0)
            return new(false, $"'{wi.Tag}' has no JSON pipeline config, so the patch list has nowhere to be saved.", []);

        var values = new Dictionary<string, string> { [wi.EffectivePatchBuildsField] = patchBuilds };
        var failed = files.Where(f => !ParameterResolver.TryUpdateJsonKeys(f, wi.Tag, values)).ToList();
        return failed.Count == 0
            ? new(true, $"Patch saved to '{wi.Tag}': {Describe(patchBuilds)}", [])
            : new(false, $"Could not update: {string.Join(", ", failed)}", []);
    }

    /// <summary>
    /// Writes the list to GlobalVariables.json. Refused unless that file names <paramref name="release"/>: the
    /// release guard would otherwise drop the value for this pipeline, or hand it to another release's pipelines.
    /// Pipelines that do not take the value (other release, patching off, own entry) are returned as not changed.
    /// </summary>
    public static PatchSaveResult SaveToAll(
        string globalVariablesFile, string release, IEnumerable<WatchItemConfig> watchItems, string patchBuilds,
        Func<WatchItemConfig, string>? releaseOf = null)
    {
        var global = ParameterResolver.ReadGlobalVariables(globalVariablesFile);
        if (global is null)
            return new(false, "No readable Global Variables file - set one up before saving a patch for all pipelines.", []);
        if (string.IsNullOrWhiteSpace(release) || !string.Equals(global.ReleaseName, release, StringComparison.OrdinalIgnoreCase))
            return new(false,
                $"Global Variables are for release '{global.ReleaseName}', this pipeline is '{release}'. Patch not saved for all pipelines.", []);

        if (!ParameterResolver.TryUpdateGlobalVariables(globalVariablesFile, new Dictionary<string, string> { [PatchKeys.Builds] = patchBuilds }))
            return new(false, $"Could not update '{globalVariablesFile}'.", []);

        releaseOf ??= ReleaseOf;
        var items = watchItems.Where(w => !string.IsNullOrWhiteSpace(w.Tag)).ToList();
        var ownEntry = ParameterResolver.PipelinesWithOwnKeys(items, w => [w.EffectivePatchBuildsField])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notChanged = new List<string>();
        foreach (var wi in items)
        {
            if (!wi.PatchEnabled) notChanged.Add($"{wi.Tag} (patching off)");
            else if (ownEntry.Contains(wi.Tag)) notChanged.Add($"{wi.Tag} (own patch entry)");
            else if (!string.Equals(releaseOf(wi), release, StringComparison.OrdinalIgnoreCase)) notChanged.Add($"{wi.Tag} (other release)");
        }
        return new(true, $"Patch saved for all {release} pipelines: {Describe(patchBuilds)}", notChanged);
    }

    /// <summary>The pipeline's <c>_ReleaseName</c> as a run would resolve it, or empty.</summary>
    public static string ReleaseOf(WatchItemConfig wi)
        => Resolve(wi).Parameters.TryGetValue("_ReleaseName", out var r) ? r : "";

    /// <summary>The patches this pipeline would install now (without a trigger file), with installer and source.</summary>
    public static IReadOnlyList<PatchRow> CurrentPatches(WatchItemConfig wi, Func<string, IEnumerable<string>>? listInstallers = null)
    {
        var settings = PipelinePatchSettings.From(wi);
        var ctx = Resolve(wi);
        var release = ctx.Parameters.TryGetValue("_ReleaseName", out var r) ? r : "";
        var source = SourceOf(ctx, settings.BuildsField);

        return PatchPlan.For(settings, ctx.Parameters)
            .Select(p =>
            {
                var installer = PatchPlan.FindSetup(p.DropLocation, listInstallers) ?? "";
                var patchRelease = ReleaseOfInstaller(installer);
                var matches = patchRelease.Length == 0 || release.Length == 0
                              || string.Equals(patchRelease, release, StringComparison.OrdinalIgnoreCase);
                return new PatchRow(p.Index, p.Folder, installer, patchRelease, matches, source);
            })
            .ToList();
    }

    private static PipelineExecutionContext Resolve(WatchItemConfig wi)
    {
        var ctx = new PipelineExecutionContext { WatchItemTag = wi.Tag };
        ParameterResolver.LoadForWatchItem(ctx, wi);
        return ctx;
    }

    private static string SourceOf(PipelineExecutionContext ctx, string key)
    {
        if (!ctx.ParameterRanks.TryGetValue(key, out var rank)
            && !ctx.ParameterRanks.TryGetValue("_" + key.TrimStart('_'), out rank))
            return "not set";
        return (ParameterRank)rank switch
        {
            ParameterRank.PipelinePin => "Pipeline",
            ParameterRank.GlobalVars => "GlobalVars",
            ParameterRank.TriggerFile => "Trigger",
            ParameterRank.RunOverride => "Run",
            _ => "Config",
        };
    }

    private static string Describe(string patchBuilds)
        => string.IsNullOrWhiteSpace(patchBuilds) ? "(no patch)" : patchBuilds;
}
