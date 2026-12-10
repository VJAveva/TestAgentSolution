using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Services;

/// <summary>
/// Handles [Token] parameter resolution for the action pipeline.
///
/// Tokens like [_BuildNumber], [_EmailAddress], [_DropLocation] are replaced
/// from two sources:
///   1. The trigger file content (CSV: _Key,Value or Key=Value per line)
///   2. Initialize → ParameterFile (CSV: _Key,Value or Key=Value per line)
///
/// Underscore-prefixed names are the unambiguous token syntax. Legacy aliases without the prefix
/// still resolve when their underscore-prefixed parameter exists; unknown bracketed prose stays literal.
/// </summary>
public static partial class ParameterResolver
{
    private static readonly Regex TokenPattern = TokenRegex();

    [GeneratedRegex(@"\[(\w+)\]")]
    private static partial Regex TokenRegex();

    private static readonly ConcurrentDictionary<string, DateTimeOffset> LastGoodJsonReads =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Loads parameters from an Initialize ParameterFile.
    /// Supports two formats:
    ///   1. Comma-delimited: <c>_Key,Value</c> or <c>Key,,val1,val2,val3</c> (multi-value joined with commas)
    ///   2. Equals-delimited: <c>Key=Value</c>
    /// Lines starting with '#' are treated as comments.
    /// Keys with leading underscore are stored both with and without the underscore
    /// so tokens like [ControllerName] and [_ControllerName] both resolve.
    /// </summary>
    public static void LoadParameterFile(
        PipelineExecutionContext ctx,
        string parameterFilePath,
        ParameterRank rank = ParameterRank.ParameterFile)
    {
        if (!File.Exists(parameterFilePath)) return;

        try
        {
            foreach (var (key, value) in ParseParameterFile(parameterFilePath))
                SetParameter(ctx, key, value, rank);
        }
        catch (IOException)
        {
            // File may be locked by another process — acceptable to skip silently
        }
    }

    /// <summary>
    /// Parses a parameter file into key-value pairs.
    /// Supports comma-delimited (<c>_Key,Value</c>) and equals-delimited (<c>Key=Value</c>) formats.
    /// For lines with multiple commas like <c>EmailAddress,,a@b.com,c@d.com</c>,
    /// the value is all parts after the first comma, joined with commas (preserving empty segments).
    /// </summary>
    public static List<(string Key, string Value)> ParseParameterFile(string filePath)
    {
        var result = new List<(string Key, string Value)>();
        if (!File.Exists(filePath)) return result;

        foreach (var line in File.ReadAllLines(filePath))
        {
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
                continue;

            // Try comma-delimited first (most parameter files use this format)
            var commaIdx = line.IndexOf(',');
            if (commaIdx > 0)
            {
                var key = line[..commaIdx].Trim();
                var value = line[(commaIdx + 1)..].Trim();
                if (!string.IsNullOrEmpty(key))
                    result.Add((key, value));
                continue;
            }

            // Fall back to equals-delimited
            var eqParts = line.Split('=', 2);
            if (eqParts.Length == 2)
            {
                var key = eqParts[0].Trim();
                var value = eqParts[1].Trim();
                if (!string.IsNullOrEmpty(key))
                    result.Add((key, value));
            }
        }

        return result;
    }

    /// <summary>
    /// Saves key-value pairs back to a parameter file in comma-delimited format.
    /// </summary>
    /// <summary>
    /// True when the path is a layered JSON config. Such a file must never be rewritten as flat
    /// key,value lines - doing so discards global/profiles/pipelines and every other pipeline's
    /// settings with it.
    /// </summary>
    public static bool IsLayeredConfig(string filePath) =>
        !string.IsNullOrEmpty(filePath)
        && filePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Sets the build number and drop location inside a layered JSON config, leaving every other
    /// key untouched. Targets pipelines[tag] when a tag is supplied, otherwise the global layer.
    /// Returns false when the file is missing or unreadable.
    /// </summary>
    public static bool TryUpdateJsonBuild(
        string filePath,
        string? pipelineTag,
        string buildNumber,
        string dropLocation)
        => TryUpdateJsonKeys(filePath, pipelineTag, new Dictionary<string, string>
        {
            ["_BuildNumber"] = buildNumber,
            ["_DropLocation"] = dropLocation,
        });

    /// <summary>
    /// Sets keys inside a layered JSON config, leaving every other key untouched. Targets pipelines[tag] when a tag
    /// is supplied, otherwise the global layer. Returns false when the file is missing or unreadable.
    /// </summary>
    public static bool TryUpdateJsonKeys(string filePath, string? pipelineTag, IReadOnlyDictionary<string, string> values)
    {
        var config = ReadJsonConfig(filePath);
        if (config is null) return false;

        var target = string.IsNullOrWhiteSpace(pipelineTag)
            ? config.Global
            : config.Pipelines.TryGetValue(pipelineTag, out var pinned)
                ? pinned
                : config.Pipelines[pipelineTag] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in values) target[key] = value;

        var json = JsonSerializer.Serialize(config, WriteJsonOptions);
        var tempPath = filePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, filePath, overwrite: true);
        return true;
    }

    /// <summary>
    /// Sets keys in the flat GlobalVariables.json, keeping every other property (including the numeric Version).
    /// Never creates the file: an absent file is the "feature off" state.
    /// </summary>
    public static bool TryUpdateGlobalVariables(string filePath, IReadOnlyDictionary<string, string> values)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(filePath)) is not System.Text.Json.Nodes.JsonObject obj)
                return false;
            foreach (var (key, value) in values) obj[key] = value;

            var tempPath = filePath + ".tmp";
            File.WriteAllText(tempPath, obj.ToJsonString(WriteJsonOptions));
            File.Move(tempPath, filePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
    };

    public static void SaveParameterFile(string filePath, IEnumerable<(string Key, string Value)> entries)
    {
        if (IsLayeredConfig(filePath))
        {
            throw new InvalidOperationException(
                $"'{Path.GetFileName(filePath)}' is a layered JSON config. Writing flat key,value lines would destroy it.");
        }

        var lines = entries.Select(e => $"{e.Key},{e.Value}").ToList();
        var tempPath = filePath + ".tmp";
        File.WriteAllLines(tempPath, lines);
        File.Move(tempPath, filePath, overwrite: true);
    }

    /// <summary>
    /// Applies a value unless a higher-ranked source already supplied that key. Equal rank still
    /// overwrites, so a later Initialize node keeps replacing an earlier one as it always has.
    /// </summary>
    public static void SetParameter(PipelineExecutionContext ctx, string key, string value, ParameterRank rank)
    {
        if (string.IsNullOrEmpty(key)) return;

        // Register before the rank check: a value that loses the race is still a live secret and can
        // still reach a log. TokenDisplay.IsSecret is the same rule the UI masks on.
        if (TokenDisplay.IsSecret(key))
            SecurityRedactor.RegisterSecretValue(value);

        Apply(ctx, key, value, rank);

        // Both [BuildNumber] and [_BuildNumber] must resolve, so the alias carries the same rank.
        if (key.StartsWith('_') && key.Length > 1)
            Apply(ctx, key[1..], value, rank);

        static void Apply(PipelineExecutionContext ctx, string key, string value, ParameterRank rank)
        {
            if (ctx.ParameterRanks.TryGetValue(key, out var winning) && winning > (int)rank)
            {
                ctx.ShadowedParameters.Add(new ShadowedParameter(key, (int)rank, winning));
                return;
            }
            if (winning < (int)rank && ctx.ParameterRanks.ContainsKey(key))
                ctx.ShadowedParameters.Add(new ShadowedParameter(key, winning, (int)rank));

            ctx.Parameters[key] = value;
            ctx.ParameterRanks[key] = (int)rank;
        }
    }

    /// <summary>Applies caller-supplied values for this run only. Outranks every file source.</summary>
    public static void ApplyRunOverrides(
        PipelineExecutionContext ctx,
        IEnumerable<KeyValuePair<string, string>> overrides)
    {
        foreach (var entry in overrides)
            SetParameter(ctx, entry.Key, entry.Value, ParameterRank.RunOverride);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Reads the layered JSON config, or null when it is missing or unreadable.</summary>
    public static PipelineParameterConfig? ReadJsonConfig(string filePath)
    {
        TryReadJsonConfig(filePath, out var config, out _);
        return config;
    }

    /// <summary>
    /// Reads a layered JSON config and retains the reason when it cannot be loaded.
    /// Successful reads are remembered only for operator diagnostics; callers still fail against
    /// the current file rather than executing from a stale copy.
    /// </summary>
    public static bool TryReadJsonConfig(
        string filePath,
        out PipelineParameterConfig? config,
        out string? failureReason)
    {
        config = null;
        failureReason = null;

        if (!File.Exists(filePath))
        {
            failureReason = $"parameter file '{filePath}' does not exist.";
            return false;
        }

        try
        {
            config = JsonSerializer.Deserialize<PipelineParameterConfig>(
                File.ReadAllText(filePath), JsonOptions);
            if (config is null)
            {
                failureReason = $"parameter file '{filePath}' does not contain a JSON object.";
                return false;
            }

            LastGoodJsonReads[Path.GetFullPath(filePath)] = DateTimeOffset.UtcNow;
            return true;
        }
        catch (JsonException ex)
        {
            var line = ex.LineNumber is long zeroBasedLine ? zeroBasedLine + 1 : (long?)null;
            var column = ex.BytePositionInLine is long zeroBasedColumn ? zeroBasedColumn + 1 : (long?)null;
            var location = line is null
                ? ""
                : column is null ? $" at line {line}" : $" at line {line}, column {column}";
            failureReason = $"parameter file '{filePath}' contains invalid JSON{location}: {ex.Message}";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failureReason = $"parameter file '{filePath}' could not be read: {ex.Message}";
            return false;
        }
    }

    /// <summary>Most recent successful JSON read for diagnostics; never used as execution input.</summary>
    public static DateTimeOffset? LastGoodJsonReadUtc(string filePath) =>
        LastGoodJsonReads.TryGetValue(Path.GetFullPath(filePath), out var loadedAt) ? loadedAt : null;

    // ── GlobalVariables.json ────────────────────────────────────────────

    /// <summary>
    /// Path of the shared <c>GlobalVariables.json</c>, set once per host at startup.
    /// <para>
    /// Empty by DEFAULT, which disables the layer entirely. That default is load-bearing twice over:
    /// a host that has not opted in behaves exactly as before, and a unit test can never pick up a
    /// real file that happens to exist on the build machine. Per-run overrides go on
    /// <see cref="PipelineExecutionContext.GlobalVariablesFile"/>, which wins over this.
    /// </para>
    /// </summary>
    public static string GlobalVariablesPath { get; set; } = "";

    /// <summary>Configuration key a host may set to move the file off its default location.</summary>
    public const string GlobalVariablesPathConfigKey = "Parameters:GlobalVariablesFile";

    /// <summary>
    /// Host opt-in: points the resolver at the shared file, falling back to
    /// <see cref="GlobalVariablesConfig.DefaultPath"/> when nothing is configured. Call once at
    /// startup. Harmless when the file does not exist - the layer simply stays inert.
    /// </summary>
    public static void UseGlobalVariablesFile(string? configuredPath) =>
        GlobalVariablesPath = string.IsNullOrWhiteSpace(configuredPath)
            ? GlobalVariablesConfig.DefaultPath
            : configuredPath;

    /// <summary>
    /// Reads <c>GlobalVariables.json</c>, or null when it is missing or not valid JSON. The file is
    /// flat, so it is read as a property bag rather than through a typed model: <c>Version</c> is a
    /// number and everything else is a token value.
    /// </summary>
    public static GlobalVariablesConfig? ReadGlobalVariables(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                File.ReadAllText(filePath), JsonOptions);
            if (raw is null) return null;

            var config = new GlobalVariablesConfig();
            foreach (var (key, element) in raw)
            {
                if (string.IsNullOrWhiteSpace(key)) continue;

                if (key.Equals(nameof(GlobalVariablesConfig.Version), StringComparison.OrdinalIgnoreCase))
                {
                    if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var version))
                        config.Version = version;
                    continue;
                }

                config.Values[key] = element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString() ?? "",
                    JsonValueKind.Null or JsonValueKind.Undefined => "",
                    _ => element.ToString(),
                };
            }

            return config;
        }
        catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Applies the shared global build to this context, and returns null on success or a
    /// caller-safe reason when the file exists but cannot be read.
    /// <para>
    /// Must run AFTER the Initialize source: a pipeline's <c>_ReleaseName</c> lives inside its own
    /// per-release config, so the release is not known until that has loaded. Order does not decide
    /// precedence - <see cref="ParameterRank.GlobalVars"/> does - it only means this cannot be first.
    /// </para>
    /// <para>
    /// A MISSING file is a silent no-op by design: that is every pipeline's behaviour today and the
    /// whole feature must stay inert until someone creates the file.
    /// </para>
    /// </summary>
    public static string? TryApplyGlobalVariables(PipelineExecutionContext ctx, string? path = null)
    {
        var file = FirstNonEmpty(path, ctx.GlobalVariablesFile, GlobalVariablesPath);
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) return null;

        var config = ReadGlobalVariables(file);
        if (config is null)
            return $"global variables file '{file}' could not be read as JSON.";

        var pipelineRelease = ctx.Parameters.TryGetValue("_ReleaseName", out var r) ? r : "";

        // Both sides must NAME a release. An unknown release cannot be proven to match, and silently
        // taking the build would install another release's product.
        var releaseMatches =
            !string.IsNullOrWhiteSpace(config.ReleaseName)
            && !string.IsNullOrWhiteSpace(pipelineRelease)
            && string.Equals(config.ReleaseName, pipelineRelease, StringComparison.OrdinalIgnoreCase);

        foreach (var (key, value) in config.Values)
        {
            if (GlobalVariablesConfig.IsReleaseScoped(key) && !releaseMatches) continue;
            SetParameter(ctx, key, value, ParameterRank.GlobalVars);
        }

        return null;

        static string FirstNonEmpty(params string?[] candidates)
            => candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)) ?? "";
    }

    /// <summary>
    /// Applies the layered JSON config: shared globals, then the named stage profile, then any
    /// build pinned to this pipeline. Each layer carries its own rank, so a pin is not undone by
    /// a profile and neither is undone by an Initialize node running later.
    /// </summary>
    public static void LoadJsonConfig(
        PipelineExecutionContext ctx,
        string filePath,
        string? profile,
        string? pipelineTag)
    {
        if (!TryReadJsonConfig(filePath, out var config, out _))
            return;

        ApplyJsonLayers(ctx, config!, profile, pipelineTag);
        TryApplyGlobalVariables(ctx);
    }

    /// <summary>
    /// As <see cref="LoadJsonConfig"/>, but reports whether the file could actually be read. A
    /// silent false here is what lets a run reach an agent with literal [Token] text.
    /// </summary>
    public static bool TryLoadJsonConfig(
        PipelineExecutionContext ctx,
        string filePath,
        string? profile,
        string? pipelineTag)
    {
        return TryLoadJsonConfig(ctx, filePath, profile, pipelineTag, out _);
    }

    public static bool TryLoadJsonConfig(
        PipelineExecutionContext ctx,
        string filePath,
        string? profile,
        string? pipelineTag,
        out string? failureReason)
    {
        if (!TryReadJsonConfig(filePath, out var config, out failureReason))
            return false;

        failureReason = TryApplyJsonConfig(ctx, config!, profile, pipelineTag, filePath);
        if (failureReason is not null)
            return false;

        // Reason deliberately dropped: this bool answers "was the LAYERED config readable", and the
        // display and validation callers restore last-good tokens from it. A bad global file is
        // reported on the run path instead, by TryLoadInitializeSource.
        TryApplyGlobalVariables(ctx);
        failureReason = null;
        return true;
    }

    /// <summary>Validates and applies an in-memory source using execution's profile and precedence rules.</summary>
    public static string? TryApplyJsonConfig(
        PipelineExecutionContext ctx,
        PipelineParameterConfig config,
        string? profile,
        string? pipelineTag,
        string sourceName)
    {
        var failure = ValidateProfile(sourceName, config, profile);
        if (failure is not null) return failure;
        ApplyJsonLayers(ctx, config, profile, pipelineTag);
        return null;
    }

    private static void ApplyJsonLayers(
        PipelineExecutionContext ctx,
        PipelineParameterConfig config,
        string? profile,
        string? pipelineTag)
    {
        foreach (var entry in config.Global)
            SetParameter(ctx, entry.Key, entry.Value, ParameterRank.Global);

        if (!string.IsNullOrWhiteSpace(profile)
            && config.Profiles.TryGetValue(profile, out var stage))
        {
            foreach (var entry in stage)
                SetParameter(ctx, entry.Key, entry.Value, ParameterRank.ParameterFile);
        }

        if (!string.IsNullOrWhiteSpace(pipelineTag)
            && config.Pipelines.TryGetValue(pipelineTag, out var pinned))
        {
            foreach (var entry in pinned)
                SetParameter(ctx, entry.Key, entry.Value, ParameterRank.PipelinePin);
        }
    }

    /// <summary>
    /// Loads one Initialize node's parameter source, returning null on success or a caller-safe
    /// reason on failure. Unlike the older void loaders, a missing file or a profile that is not in
    /// the file is REPORTED rather than skipped: silently continuing is what let a run reach an
    /// agent with literal [Token] text, failing far from the real cause.
    /// </summary>
    public static string? TryLoadInitializeSource(
        PipelineExecutionContext ctx,
        string filePath,
        string? profile,
        string? pipelineTag)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return "no ParameterFile is configured.";

        if (!File.Exists(filePath))
            return $"parameter file '{filePath}' does not exist.";

        if (!IsLayeredConfig(filePath))
        {
            LoadParameterFile(ctx, filePath);
            return TryApplyGlobalVariables(ctx);
        }

        if (!TryReadJsonConfig(filePath, out var config, out var readFailure))
            return readFailure;

        var profileFailure = TryApplyJsonConfig(ctx, config!, profile, pipelineTag, filePath);
        if (profileFailure is not null)
            return profileFailure;

        return TryApplyGlobalVariables(ctx);
    }

    private static string? ValidateProfile(
        string filePath,
        PipelineParameterConfig config,
        string? profile)
    {
        if (config.Profiles.Count > 0 && string.IsNullOrWhiteSpace(profile))
            return $"Initialize Profile is empty; file defines: {string.Join(", ", config.Profiles.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))}.";

        if (!string.IsNullOrWhiteSpace(profile) && !config.Profiles.ContainsKey(profile))
        {
            var known = config.Profiles.Count == 0
                ? "the file defines no profiles"
                : "file defines: " + string.Join(", ", config.Profiles.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
            return $"Initialize Profile '{profile}' is not defined in '{Path.GetFileName(filePath)}'; {known}.";
        }

        return null;
    }

    /// <summary>
    /// Fields of an <see cref="ActionConfig"/> that are NOT substituted before use, so a bracketed
    /// value in them is literal text rather than a token. Everything else is discovered by
    /// reflection: an explicit include-list drifts out of date the moment a field is added, which is
    /// how <c>To</c>, <c>Title</c> and <c>Body</c> went unchecked and mailed literal "[_EmailCheck]".
    /// </summary>
    private static readonly HashSet<string> NonSubstitutedFields = new(StringComparer.Ordinal)
    {
        nameof(ActionConfig.NodeType),
        nameof(ActionConfig.NodeId),
        nameof(ActionConfig.Tag),
        nameof(ActionConfig.ResolvedTag),
        nameof(ActionConfig.Order),
        nameof(ActionConfig.Comment),
        nameof(ActionConfig.SkipReason),
        nameof(ActionConfig.SkippedBy),
        nameof(ActionConfig.RetryBackoff),
        nameof(ActionConfig.RetryOnExitCodes),
    };

    /// <summary>Cached because this runs once per action on the dispatch path.</summary>
    private static readonly System.Reflection.PropertyInfo[] SubstitutedFields =
        typeof(ActionConfig)
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string)
                        && p.CanRead
                        && !NonSubstitutedFields.Contains(p.Name))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// Token names referenced by an action that have no value in the context. Covers every field
    /// <see cref="ResolveAction"/> substitutes — the command line AND the email delivery fields —
    /// because an unresolved token anywhere means a parameter source failed to load. A non-empty
    /// result must stop the action: running on sends literal "[Token]" text to a shell or a mailbox.
    /// </summary>
    public static List<string> FindUnresolvedTokens(ActionConfig action, PipelineExecutionContext ctx)
    {
        return ReferencedTokens(action, ctx)
            .Select(t => t.Name)
            .Where(name => !TryGetParameter(ctx, name, out _))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Computed token: the product build, plus the selected patches when the pipeline installs any.</summary>
    public const string BuildLabelKey = "_BuildLabel";

    /// <summary>Template text that was never filled in, e.g. <c>&lt;copy from current file on JVGR22&gt;</c>.</summary>
    public static bool IsPlaceholderText(string? value)
    {
        var v = value?.Trim() ?? "";
        return v.Length >= 2 && v[0] == '<' && v[^1] == '>';
    }

    /// <summary>Tokens an action uses whose value is still placeholder text. A non-empty result must stop the action.</summary>
    public static List<string> FindPlaceholderTokens(ActionConfig action, PipelineExecutionContext ctx) =>
        ReferencedTokens(action, ctx)
            .Select(t => t.Name)
            .Where(name => TryGetParameter(ctx, name, out var value) && IsPlaceholderText(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Token lookup for display, through the run's own resolver (computed tokens included).</summary>
    public static Func<string, (string Value, TokenLayer Layer)?> DisplayLookup(PipelineExecutionContext ctx)
        => name => TryGetParameter(ctx, name, out var v) ? (v, TokenLayer.Unknown) : null;

    /// <summary>A parameter value, including computed tokens that are never stored.</summary>
    public static bool TryGetParameter(PipelineExecutionContext ctx, string key, out string value)
    {
        if (ctx.Parameters.TryGetValue(key, out var stored))
        {
            value = stored;
            return true;
        }

        return TryGetComputed(key, k => ctx.Parameters.TryGetValue(k, out var v) ? v : null, ctx.Patch, out value);
    }

    /// <summary>
    /// Computed tokens ([_BuildLabel], [_PatchBuildNumber]) from stored values. The run and the editor preview both call
    /// this, each with its own lookup, so they cannot disagree. A stored value of the same key wins and is checked first.
    /// </summary>
    public static bool TryGetComputed(string key, Func<string, string?> lookup, PipelinePatchSettings? patch, out string value)
    {
        value = "";
        // Before any lookup: a lookup that itself falls back to this method would otherwise recurse.
        var isLabel = key.Equals(BuildLabelKey, StringComparison.OrdinalIgnoreCase);
        if (!isLabel && !key.Equals(PatchKeys.BuildNumber, StringComparison.OrdinalIgnoreCase)) return false;

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "_BuildNumber", patch?.BuildsField ?? PatchKeys.Builds })
            if (lookup(name) is { } found) parameters[name] = found;

        if (isLabel)
        {
            if (!parameters.TryGetValue("_BuildNumber", out var build)) return false;
            value = PatchPlan.BuildLabel(build, patch, parameters);
            return true;
        }

        // a value set by hand, or the pass value inside a RunWhen step, is stored and wins before this
        if (PatchPlan.LastBuildNumber(patch, parameters) is not { } patchBuild) return false;
        value = patchBuild;
        return true;
    }

    /// <summary>Canonical token names and consuming fields, shared by authoring and the execution gate.</summary>
    public static IEnumerable<(string Name, string Field)> ReferencedTokens(
        ActionConfig action, PipelineExecutionContext ctx)
    {
        foreach (var field in SubstitutedFields)
        {
            if (field.GetValue(action) is not string value || value.Length == 0) continue;

            foreach (Match match in TokenPattern.Matches(value))
            {
                var key = match.Groups[1].Value;
                var lookupKey = key.StartsWith('_') ? key : "_" + key;
                if (key.StartsWith('_') || ctx.Parameters.ContainsKey(lookupKey))
                    yield return (lookupKey, field.Name);
            }
        }
    }

    /// <summary>
    /// Resolves every Initialize source declared by a WatchItem, honouring each node's Profile.
    /// Always prefer this over calling <see cref="ParseParameterFile"/> directly: that is the CSV
    /// parser, and pointing it at a JSON config turns whole lines into keys.
    /// </summary>
    public static void LoadForWatchItem(PipelineExecutionContext ctx, WatchItemConfig watchItem)
    {
        if (string.IsNullOrEmpty(ctx.WatchItemTag))
            ctx.WatchItemTag = watchItem.Tag;
        ctx.Patch ??= PipelinePatchSettings.From(watchItem);

        foreach (var init in CollectInitializeNodes(watchItem))
        {
            if (init.ParameterFile.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                LoadJsonConfig(ctx, init.ParameterFile, init.Profile, watchItem.Tag);
            else
                LoadParameterFile(ctx, init.ParameterFile);
        }

        // Also covers a pipeline whose Initialize is a plain .txt, and a pipeline with no Initialize
        // at all - neither reaches the JSON loader above.
        TryApplyGlobalVariables(ctx);
    }

    /// <summary>Every Initialize node under a WatchItem, in declaration order, at any depth.</summary>
    public static List<InitializeConfig> CollectInitializeNodes(WatchItemConfig watchItem)
    {
        var nodes = new List<InitializeConfig>();
        foreach (var ev in watchItem.Events)
            Walk(ev.Children, nodes);
        return nodes;

        static void Walk(List<IActionNode> children, List<InitializeConfig> into)
        {
            foreach (var child in children)
            {
                if (child is InitializeConfig init && !string.IsNullOrWhiteSpace(init.ParameterFile))
                    into.Add(init);
                else if (child is ActionGroupConfig group)
                    Walk(group.Children, into);
            }
        }
    }

    /// <summary>
    /// Tags of the pipelines whose own "pipelines" entry sets _BuildNumber or _DropLocation. That entry
    /// outranks GlobalVars, so "Apply build to all pipelines" does not change what these pipelines run.
    /// </summary>
    public static IReadOnlyList<string> PipelinesWithOwnBuild(IEnumerable<WatchItemConfig> watchItems)
        => PipelinesWithOwnKeys(watchItems, _ => ["_BuildNumber", "_DropLocation"]);

    /// <summary>Tags of the pipelines whose own "pipelines" entry sets any of the keys <paramref name="keysOf"/> names.</summary>
    public static IReadOnlyList<string> PipelinesWithOwnKeys(
        IEnumerable<WatchItemConfig> watchItems, Func<WatchItemConfig, IReadOnlyCollection<string>> keysOf)
    {
        var tags = new List<string>();
        foreach (var wi in watchItems)
        {
            if (string.IsNullOrWhiteSpace(wi.Tag)) continue;

            var keys = keysOf(wi);
            var hasOwn = CollectInitializeNodes(wi)
                .Where(init => IsLayeredConfig(init.ParameterFile))
                .Select(init => ReadJsonConfig(init.ParameterFile))
                .Any(cfg => cfg is not null
                            && cfg.Pipelines.TryGetValue(wi.Tag, out var entry)
                            && entry.Keys.Any(k => keys.Contains(k, StringComparer.OrdinalIgnoreCase)));
            if (hasOwn) tags.Add(wi.Tag);
        }
        return tags;
    }

    /// <summary>
    /// Replaces all [Token] placeholders in a string with resolved values.
    /// Unresolved tokens are left as-is.
    /// </summary>
    public static string Resolve(string template, PipelineExecutionContext ctx)
    {
        if (string.IsNullOrEmpty(template)) return template;

        return TokenPattern.Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            var lookupKey = key.StartsWith('_') ? key : "_" + key;
            return TryGetParameter(ctx, lookupKey, out var val) ? val : match.Value;
        });
    }

    /// <summary>
    /// Resolves all token fields in an ActionConfig.
    /// Returns a copy with resolved strings (does not mutate original).
    /// </summary>
    public static ActionConfig ResolveAction(ActionConfig action, PipelineExecutionContext ctx) => new()
    {
        Type = action.Type,
        AgentName = Resolve(action.AgentName, ctx),
        Command = Resolve(action.Command, ctx),
        Parameters = Resolve(action.Parameters, ctx),
        Timeout = action.Timeout,
        PollInterval = action.PollInterval,
        FailAndContinue = action.FailAndContinue,
        IsReboot = action.IsReboot,
        Order = action.Order,
        CompletionCheckCommand = Resolve(action.CompletionCheckCommand, ctx),
        SecretEnv = Resolve(action.SecretEnv, ctx),
        CompletionPollIntervalSeconds = action.CompletionPollIntervalSeconds,
        UserName = Resolve(action.UserName, ctx),
        Password = Resolve(action.Password, ctx),
        From = Resolve(action.From, ctx),
        To = Resolve(action.To, ctx),
        Cc = Resolve(action.Cc, ctx),
        Title = Resolve(action.Title, ctx),
        Body = Resolve(action.Body, ctx),
        Attachment = Resolve(action.Attachment, ctx),
        Embed = Resolve(action.Embed, ctx),
        LargeFilesShare = Resolve(action.LargeFilesShare, ctx),
    };

    /// <summary>
    /// Loads parameters from the trigger file.
    /// Supports two formats per line:
    ///   1. Comma-delimited: <c>_Key,Value</c>  (same format as parameter files)
    ///   2. Equals-delimited: <c>Key=Value</c>
    /// Lines starting with '#' are treated as comments.
    /// Keys with a leading underscore are stored both with and without the underscore
    /// so tokens like [BuildNumber] and [_BuildNumber] both resolve.
    /// </summary>
    public static void LoadTriggerFile(PipelineExecutionContext ctx, string triggerFilePath)
    {
        if (!File.Exists(triggerFilePath)) return;

        // A .json trigger must never reach ParseParameterFile: the CSV parser turns whole JSON
        // lines into key names, which is how a secret once ended up inside a key.
        if (IsLayeredConfig(triggerFilePath))
        {
            LoadJsonTrigger(ctx, triggerFilePath);
            return;
        }

        try
        {
            foreach (var (key, value) in ParseParameterFile(triggerFilePath))
                SetParameter(ctx, key, value, ParameterRank.TriggerFile);
        }
        catch (IOException)
        {
            // Trigger file may still be locked by writer — acceptable to skip silently
        }
    }

    /// <summary>
    /// Applies a layered JSON trigger. Every layer lands at <see cref="ParameterRank.TriggerFile"/>
    /// because the whole file describes this one run, unlike a config where the layers rank apart.
    /// Profiles are not applied: profile is an Initialize-node attribute and is unknown here.
    /// </summary>
    private static void LoadJsonTrigger(PipelineExecutionContext ctx, string filePath)
    {
        var config = ReadJsonConfig(filePath);
        if (config is null) return;

        foreach (var entry in config.Global)
            SetParameter(ctx, entry.Key, entry.Value, ParameterRank.TriggerFile);

        if (!string.IsNullOrEmpty(ctx.WatchItemTag)
            && config.Pipelines.TryGetValue(ctx.WatchItemTag, out var pinned))
        {
            foreach (var entry in pinned)
                SetParameter(ctx, entry.Key, entry.Value, ParameterRank.TriggerFile);
        }
    }
}
