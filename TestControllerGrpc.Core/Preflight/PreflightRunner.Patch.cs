using System.Text.RegularExpressions;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Core.Preflight;

// PatchBuild requirement section 5: patch checks, plus argument checks that also catch product-build mistakes.
public sealed partial class PreflightRunner
{
    /// <summary>Tokens a <c>RunWhen="EachPatch"</c> pass sets for itself, so they need no config value.</summary>
    private static readonly HashSet<string> PerPassKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        PatchKeys.BuildNumber, PatchKeys.DropLocation, PatchKeys.Setup, PatchKeys.Index, PatchKeys.Count,
    };

    private const string InstallerPattern = "*_Patch*.exe";

    [GeneratedRegex(@"_Patch(\d+)\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex PatchNumberRegex();

    [GeneratedRegex(@"\[(\w+)\]")]
    private static partial Regex TokenRegex();

    private void CheckPatch(PreflightRequest request, PipelineExecutionContext ctx, PreflightReport report)
    {
        if (request.Pipeline is not { } pipeline) return;
        const string G = PreflightGroups.InstallSources;

        var scoped = ActionsWithRunWhen(request);
        var patchSteps = scoped.Count(a => a.RunWhen.Length > 0);
        var settings = PipelinePatchSettings.From(pipeline);
        if (!settings.Enabled)
        {
            if (patchSteps > 0)
                report.Checks.Add(new PreflightCheck(G, "Patch", PreflightStatus.Info,
                    $"Patching is off for this pipeline - {patchSteps} patch step(s) will be skipped."));

            var always = scoped
                .Where(a => a.RunWhen.Length == 0
                            && ParameterResolver.ReferencedTokens(a.Action, ctx).Any(t => t.Name.StartsWith("_Patch", StringComparison.OrdinalIgnoreCase)))
                .Select(a => StepName(a.Action))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (always.Count > 0)
                report.Checks.Add(new PreflightCheck(G, "Patch tokens", PreflightStatus.Info,
                    $"Patching is off, but {always.Count} step(s) use [_Patch*] tokens and are not marked to run per patch, so they run on every build: "
                    + string.Join(", ", always.Take(5).Select(s => $"'{s}'")) + (always.Count > 5 ? ", ..." : "") + ".",
                    "Set Run = once per patch on the group or Ref that installs the patch."));
            return;
        }

        var passes = PatchPlan.For(settings, ctx.Parameters);
        if (passes.Count == 0)
        {
            report.Checks.Add(new PreflightCheck(G, $"[{settings.BuildsField}]", PreflightStatus.Fail,
                "Patch selected but no patch build set - use Browse Patch.",
                "Pick a patch in Node Properties (Browse Patch), or untick \"Install a patch on top of the product build\".", RuleIds.PatchBuildSet));
            return;
        }

        var release = ctx.Parameters.TryGetValue("_ReleaseName", out var r) ? r : "";
        var numbers = new List<int>();
        foreach (var pass in request.StaticOnly ? Array.Empty<PatchPass>() : passes)
        {
            var name = $"Patch {pass.Index}/{pass.Count} '{pass.Folder}'";
            var access = _fs.CheckDirectory(pass.DropLocation);
            if (access == PathAccess.Denied)
            {
                report.Checks.Add(new PreflightCheck(G, name, PreflightStatus.Warn,
                    $"'{pass.DropLocation}' could not be checked - {_fs.Identity} is denied access.",
                    $"Confirm '{pass.DropLocation}' is readable by the account that runs the pipeline."));
                continue;
            }
            if (access == PathAccess.Missing)
            {
                report.Checks.Add(new PreflightCheck(G, name, PreflightStatus.Fail,
                    $"'{pass.DropLocation}' does not exist.",
                    "Pick the patch again with Browse Patch, or correct the patch base path."));
                continue;
            }

            var setupFolder = Path.Combine(pass.DropLocation, PatchPlan.SetupFolder);
            var installers = _fs.ListFiles(setupFolder, InstallerPattern);
            if (installers is null)
            {
                report.Checks.Add(new PreflightCheck(G, name, PreflightStatus.Warn,
                    $"Could not list '{setupFolder}' as {_fs.Identity}.",
                    $"Confirm '{setupFolder}' is readable by the account that runs the pipeline."));
                continue;
            }
            // The run refuses to guess between installers, so several is a failure here too.
            if (installers.Count != 1)
            {
                report.Checks.Add(new PreflightCheck(G, name, PreflightStatus.Fail,
                    installers.Count == 0
                        ? $"No patch installer ({InstallerPattern}) in '{setupFolder}'."
                        : $"{installers.Count} patch installers in '{setupFolder}' ({string.Join(", ", installers)}); the run needs exactly one.",
                    "Pick the patch build folder itself (the one holding Deliverables), not a parent or a sub-folder."));
                continue;
            }

            var installer = installers[0];
            var patchRelease = PatchBuildStore.ReleaseOfInstaller(installer);
            if (patchRelease.Length == 0)
                report.Checks.Add(new PreflightCheck(G, name, PreflightStatus.Warn,
                    $"Installer '{installer}' does not follow <Release>_PatchNN.exe, so its release cannot be checked."));
            else if (release.Length > 0 && !string.Equals(patchRelease, release, StringComparison.OrdinalIgnoreCase))
            {
                report.Checks.Add(new PreflightCheck(G, name, PreflightStatus.Fail,
                    $"Patch is for {patchRelease}, pipeline release is {release}.",
                    "Pick a patch built for this release.", RuleIds.ReleasePatchSupported));
                continue;
            }

            if (PatchNumberRegex().Match(installer) is { Success: true } m)
                numbers.Add(int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
            report.Checks.Add(new PreflightCheck(G, name, PreflightStatus.Pass, $"{installer} in '{pass.DropLocation}'."));
        }

        if (numbers.Count > 1 && numbers.Zip(numbers.Skip(1)).Any(p => p.Second <= p.First))
            report.Checks.Add(new PreflightCheck(G, "Patch order", PreflightStatus.Warn,
                $"Patch numbers are not ascending without duplicates ({string.Join(", ", numbers)}).",
                "Reorder the patch list so each patch is installed after the one it builds on."));

        if (!ctx.Parameters.TryGetValue("_PatchInstaller", out var patchInstaller) || string.IsNullOrWhiteSpace(patchInstaller))
            report.Checks.Add(new PreflightCheck(G, "[_PatchInstaller]", PreflightStatus.Fail,
                "Patch selected but [_PatchInstaller] is not set.",
                "Set _PatchInstaller in the pipeline config (Global or Profile), like _Installer.", RuleIds.ReleasePatchSupported));

        // Listed like the product tokens even when no step names them directly (a no-op when already probed).
        if (!request.StaticOnly)
        {
            ProbePathToken("_PatchInstaller", ctx, report);
            ProbePathToken("_PatchResponse", ctx, report);
        }

        CheckSwappedPaths(pipeline, ctx, passes, report);
    }

    private static void CheckSwappedPaths(
        WatchItemConfig pipeline, PipelineExecutionContext ctx, IReadOnlyList<PatchPass> passes, PreflightReport report)
    {
        var productBase = pipeline.BuildBasePath;
        var patchBase = pipeline.PatchBuildBasePath;
        var productDrop = ctx.Parameters.TryGetValue("_DropLocation", out var d) ? d : "";

        var swapped = passes.Any(p => IsUnder(p.DropLocation, productBase) && !IsUnder(p.DropLocation, patchBase))
                      || (IsUnder(productDrop, patchBase) && !IsUnder(productDrop, productBase));
        if (swapped)
            report.Checks.Add(new PreflightCheck(PreflightGroups.InstallSources, "Product / patch paths", PreflightStatus.Warn,
                "Product and patch look swapped: a patch is under the product base path, or the product build is under the patch base path.",
                "Use Browse Build for the product and Browse Patch for the patch."));

        static bool IsUnder(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root)) return false;
            var prefix = root.TrimEnd('\\', '/') + "\\";
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Argument mistakes the agent cannot report clearly: a value with spaces in an unquoted argument is split by
    /// the batch file, and a doubled separator inside a UNC path is a JSON over-escape.
    /// </summary>
    private void CheckArguments(PreflightRequest request, PipelineExecutionContext ctx, PreflightReport report)
    {
        const string G = PreflightGroups.Settings;
        var warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var action in ActionsInScope(request))
        {
            var parameters = action.Parameters ?? "";
            foreach (Match match in TokenRegex().Matches(parameters))
            {
                var key = match.Groups[1].Value.StartsWith('_') ? match.Groups[1].Value : "_" + match.Groups[1].Value;
                if (IsSecret(key) || !ctx.Parameters.TryGetValue(key, out var value)) continue;
                if (!value.Contains(' ') || parameters[..match.Index].Count(c => c == '"') % 2 == 1) continue;
                if (!warned.Add("space:" + key)) continue;

                report.Checks.Add(new PreflightCheck(G, $"[{key}]", PreflightStatus.Warn,
                    $"Value '{value}' contains spaces but is passed unquoted in step '{StepName(action)}', so it arrives as several arguments.",
                    $"Wrap it in quotes in the step's Parameters: \"[{key}]\"."));
            }
        }

        foreach (var (key, value) in ctx.Parameters)
        {
            if (!key.StartsWith('_') || IsSecret(key) || !value.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            if (value.IndexOf(@"\\", 2, StringComparison.Ordinal) < 0) continue;

            report.Checks.Add(new PreflightCheck(G, $"[{key}]", PreflightStatus.Warn,
                $"'{value}' has a doubled backslash inside the path.",
                "In the JSON config write each backslash as \\\\ once (\"\\\\\\\\server\\\\share\"), not twice."));
        }
    }

    private static string StepName(ActionConfig action) => string.IsNullOrWhiteSpace(action.Tag) ? action.ResolvedTag : action.Tag;

    private static bool IsSecret(string key) =>
        SecretMarkers.Any(marker => key.Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>Per-pass patch tokens are computed for each pass (or the step is skipped), so they need no config value.</summary>
    internal static bool IsPerPassToken(string token, bool underRunWhen)
        => underRunWhen && PerPassKeys.Contains("_" + token.Trim('[', ']').TrimStart('_'));

    /// <summary>Every action in scope with the nearest enclosing RunWhen (empty when none), Refs expanded.</summary>
    internal static IReadOnlyList<(ActionConfig Action, string RunWhen)> ActionsWithRunWhen(PreflightRequest request)
    {
        var roots = request.Nodes.Count > 0
            ? request.Nodes
            : request.Pipeline?.Events.SelectMany(e => e.Children).ToList() ?? [];

        var result = new List<(ActionConfig, string)>();
        Walk(roots, "", new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return result;

        void Walk(IEnumerable<IActionNode> nodes, string runWhen, HashSet<string> visiting)
        {
            foreach (var node in nodes)
            {
                switch (node)
                {
                    case ActionConfig action:
                        result.Add((action, runWhen));
                        break;
                    case ActionGroupConfig group:
                        Walk(group.Children, Inner(group.RunWhen, runWhen), visiting);
                        break;
                    case RefConfig reference:
                        if (!visiting.Add(reference.TemplateID)) break;
                        var template = request.Config.Templates.FirstOrDefault(t =>
                            string.Equals(t.ID, reference.TemplateID, StringComparison.OrdinalIgnoreCase));
                        if (template is not null) Walk(template.Children, Inner(reference.RunWhen, runWhen), visiting);
                        visiting.Remove(reference.TemplateID);
                        break;
                }
            }
        }

        static string Inner(string? own, string outer) => string.IsNullOrWhiteSpace(own) ? outer : own;
    }
}
