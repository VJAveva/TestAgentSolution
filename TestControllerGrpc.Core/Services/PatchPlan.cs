using TestControllerGrpc.Models;

namespace TestControllerGrpc.Services;

/// <summary>A pipeline's patch settings, as declared on its WatchItem.</summary>
public sealed record PipelinePatchSettings(bool Enabled, string BuildsField, string BasePath)
{
    public static PipelinePatchSettings From(WatchItemConfig wi)
        => new(wi.PatchEnabled, wi.EffectivePatchBuildsField, wi.PatchBuildBasePath);
}

/// <summary>One pass of a <c>RunWhen="EachPatch"</c> step: the patch it installs and where that patch is.</summary>
public sealed record PatchPass(int Index, int Count, string Folder, string DropLocation, string Setup = "")
{
    /// <summary>Shown in the group path of every result of this pass, so N passes of one step can be told apart.</summary>
    public string Label => $"Patch {Index}/{Count} - {Folder}";
}

/// <summary>Turns a pipeline's patch settings and run parameters into the ordered list of patches to install.</summary>
public static class PatchPlan
{
    /// <summary>Exit code of Install_WSP_Patch.bat (and msiexec) for "installed, restart needed".</summary>
    public const int RestartNeededExitCode = 3010;

    public const string RestartNeededNote = "installed - restart needed";

    /// <summary>Folder under a patch build that holds the patch installer.</summary>
    public static readonly string SetupFolder = Path.Combine("Deliverables", "System Platform");

    /// <summary>
    /// Ordered patch passes, or none when the pipeline has patching off or no patch is set. Relative folder
    /// names are placed under the base path; a full path is used as given.
    /// </summary>
    public static IReadOnlyList<PatchPass> For(
        PipelinePatchSettings? settings, IReadOnlyDictionary<string, string> parameters)
    {
        if (settings is not { Enabled: true }) return [];

        var folders = PatchKeys.SplitBuilds(Lookup(parameters, settings.BuildsField));
        var passes = new List<PatchPass>(folders.Count);
        for (var i = 0; i < folders.Count; i++)
        {
            var folder = folders[i];
            var drop = Path.IsPathRooted(folder) || string.IsNullOrWhiteSpace(settings.BasePath)
                ? folder
                : Path.Combine(settings.BasePath, folder);
            passes.Add(new PatchPass(i + 1, folders.Count, Path.GetFileName(folder.TrimEnd('\\', '/')), drop));
        }
        return passes;
    }

    /// <summary>
    /// The patch installer file name in <paramref name="dropLocation"/>, or null when there is none or more than one
    /// (guessing between two installers could install the wrong patch).
    /// </summary>
    public static string? FindSetup(string dropLocation, Func<string, IEnumerable<string>>? listInstallers = null)
    {
        var folder = Path.Combine(dropLocation, SetupFolder);
        listInstallers ??= ListInstallers;
        var found = listInstallers(folder).Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary><c>[_BuildLabel]</c>: the product build, plus the selected patches when patching is on.</summary>
    public static string BuildLabel(string buildNumber, PipelinePatchSettings? settings, IReadOnlyDictionary<string, string> parameters)
        => LabelOf(buildNumber, Describe(For(settings, parameters)));

    /// <summary>Built-in <c>[_PatchBuildNumber]</c> outside a patch pass: the folder name of the last patch, or null.</summary>
    public static string? LastBuildNumber(PipelinePatchSettings? settings, IReadOnlyDictionary<string, string> parameters)
        => For(settings, parameters) is { Count: > 0 } passes ? passes[^1].Folder : null;

    /// <summary>Patch folders in install order, comma-separated; empty when there are none.</summary>
    public static string Describe(IEnumerable<PatchPass> passes) => string.Join(", ", passes.Select(p => p.Folder));

    /// <summary>The last patch of a <see cref="Describe"/> list - the run's <c>[_PatchBuildNumber]</c>; empty when none.</summary>
    public static string LastOf(string? patches)
        => (patches ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } p ? p[^1] : "";

    /// <summary>"B1 + P01, P02", or just the build when there is no patch.</summary>
    public static string LabelOf(string buildNumber, string patches)
        => string.IsNullOrWhiteSpace(patches) ? buildNumber
            : string.IsNullOrWhiteSpace(buildNumber) ? patches
            : $"{buildNumber} + {patches}";

    private static IEnumerable<string> ListInstallers(string folder)
        => Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*_Patch*.exe") : [];

    private static string? Lookup(IReadOnlyDictionary<string, string> parameters, string key)
    {
        if (parameters.TryGetValue(key, out var v)) return v;
        var underscored = "_" + key.TrimStart('_');
        return parameters.TryGetValue(underscored, out v) ? v : null;
    }
}
