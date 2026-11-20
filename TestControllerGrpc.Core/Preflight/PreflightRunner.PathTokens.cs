using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Core.Preflight;

// Token-resolution follow-up (docs/issues/Prompt_Investigate_TokenResolution.md, Part 2 items 4 and 5):
// every file/folder token the run uses gets its own existence row, not only the four product tokens.
public sealed partial class PreflightRunner
{
    /// <summary>Name endings that mark a token as a file or folder path.</summary>
    private static readonly string[] PathTokenSuffixes = ["Installer", "Setup", "Folder", "Path", "DropLocation", "Response"];

    /// <summary>Inputs the run reads; missing is a failure. Folder/Path may be outputs the run creates.</summary>
    private static readonly string[] InputTokenSuffixes = ["Installer", "Setup", "DropLocation", "Response"];

    internal static bool IsPathToken(string key) =>
        PathTokenSuffixes.Any(s => key.EndsWith(s, StringComparison.OrdinalIgnoreCase));

    private void CheckPathTokens(PreflightRequest request, PipelineExecutionContext ctx, PreflightReport report)
    {
        var used = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var patching = request.Pipeline is { } p && PipelinePatchSettings.From(p).Enabled;
        foreach (var (action, runWhen) in ActionsWithRunWhen(request))
        {
            if (runWhen.Length > 0 && !patching) continue; // skipped by the run, so nothing to check
            foreach (var (name, _) in ParameterResolver.ReferencedTokens(action, ctx))
                if (IsPathToken(name) && !IsSecret(name) && !IsPerPassToken(name, runWhen.Length > 0))
                    used.Add(name);
        }

        foreach (var key in used)
            ProbePathToken(key, ctx, report);
    }

    /// <summary>One PASS/FAIL/WARN/INFO row for a path token, unless the token already has a row or no usable value.</summary>
    private void ProbePathToken(string key, PipelineExecutionContext ctx, PreflightReport report)
    {
        var (source, agentRoot) = InstallSourceRoots(ctx);
        var row = $"[{key}]";
        // The fixed product probes and the install-source check already own a row for this token.
        if (report.Checks.Any(c => string.Equals(c.Name, row, StringComparison.OrdinalIgnoreCase))) return;
        if (!ctx.Parameters.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw)) return; // token check reports it

        var value = ParameterResolver.Resolve(raw, ctx).Trim().Trim('"');
        if (value.Contains('[') || (!value.Contains('\\') && !value.Contains('/'))) return; // unresolved / bare name

        var input = InputTokenSuffixes.Any(s => key.EndsWith(s, StringComparison.OrdinalIgnoreCase));

        if (value.StartsWith(@"\\", StringComparison.Ordinal))
        {
            ProbeAny(report, PreflightGroups.ControllerFiles, row, value, value, input,
                $"Create '{value}', or correct [{key}] in the parameter file.");
        }
        else if (agentRoot is not null && value.StartsWith(agentRoot, StringComparison.OrdinalIgnoreCase))
        {
            var relative = value[agentRoot.Length..].TrimStart('\\', '/');
            if (source is null)
            {
                report.Checks.Add(new PreflightCheck(PreflightGroups.InstallSources, row, PreflightStatus.Info,
                    $"'{value}' is on the agent and is not checked: [_InstallFolder] is not set or not reachable, so there is no copy source to look in."));
                return;
            }
            ProbeAny(report, PreflightGroups.InstallSources, row, Path.Combine(source, relative), value, input,
                $"Restore '{relative}' under '{source}' - the agent copy is made from that folder.");
        }
        else if (Path.IsPathRooted(value))
        {
            report.Checks.Add(new PreflightCheck(PreflightGroups.InstallSources, row, PreflightStatus.Info,
                $"'{value}' is local to the machine that runs the step and is not checked from the controller."));
        }
        else
        {
            var path = ControllerPath(value, ctx);
            ProbeAny(report, PreflightGroups.ControllerFiles, row, path, path, input,
                $"Create '{path}', or correct [{key}] in the parameter file.");
        }
    }

    /// <summary>Controller folder the agents copy from, and the agent root it maps to; nulls when unknown.</summary>
    private (string? Source, string? AgentRoot) InstallSourceRoots(PipelineExecutionContext ctx)
    {
        var release = ctx.Parameters.TryGetValue("_ReleaseName", out var r) && !string.IsNullOrWhiteSpace(r) ? r : null;
        if (release is null) return (null, null);

        var agentRoot = $@"C:\TestSetup\{release}\";
        if (!ctx.Parameters.TryGetValue("_InstallFolder", out var raw) || string.IsNullOrWhiteSpace(raw)) return (null, agentRoot);

        var source = ControllerPath(ParameterResolver.Resolve(raw, ctx), ctx);
        return (_fs.CheckDirectory(source) == PathAccess.Exists ? source : null, agentRoot);
    }

    /// <summary>Probe that accepts a file or a folder, since a token name does not say which.</summary>
    private void ProbeAny(PreflightReport report, string group, string name, string path, string shown, bool input, string fixHint)
    {
        var file = _fs.CheckFile(path);
        var access = file == PathAccess.Exists ? file : _fs.CheckDirectory(path);
        if (access != PathAccess.Exists && file == PathAccess.Denied) access = PathAccess.Denied;

        var where = string.Equals(path, shown, StringComparison.OrdinalIgnoreCase) ? $"'{path}'" : $"'{shown}' (copied from '{path}')";
        report.Checks.Add(access switch
        {
            PathAccess.Exists => new PreflightCheck(group, name, PreflightStatus.Pass, where),
            PathAccess.Denied => new PreflightCheck(group, name, PreflightStatus.Warn,
                $"'{path}' could not be checked - {_fs.Identity} is denied access.",
                $"Confirm '{path}' is reachable by the account that runs the pipeline."),
            _ when input => new PreflightCheck(group, name, PreflightStatus.Fail, $"{where} does not exist.", fixHint),
            _ => new PreflightCheck(group, name, PreflightStatus.Warn,
                $"{where} does not exist yet. Fine if an earlier step creates it.", fixHint),
        });
    }
}
