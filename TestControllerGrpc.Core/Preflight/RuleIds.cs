namespace TestControllerGrpc.Core.Preflight;

/// <summary>Stable ids for Validate All findings; pipelines/kb/rules.json refers to these. The message stays free text.</summary>
public static class RuleIds
{
    public const string TokenResolves = "TOKEN_RESOLVES";
    public const string PatchBuildSet = "PATCH_BUILD_SET";
    public const string NoPlaceholder = "NO_PLACEHOLDER";
    public const string ReleasePatchSupported = "RELEASE_PATCH_SUPPORTED";
    public const string TemplateExists = "TEMPLATE_EXISTS";
    public const string TagUnique = "TAG_UNIQUE";
    public const string ParamFileExists = "PARAM_FILE_EXISTS";

    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        TokenResolves, PatchBuildSet, NoPlaceholder, ReleasePatchSupported, TemplateExists, TagUnique, ParamFileExists,
    };
}
