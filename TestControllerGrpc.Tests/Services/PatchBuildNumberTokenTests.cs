using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

/// <summary>[_PatchBuildNumber]: the folder name of the last _PatchBuilds entry, for patch pipelines only.</summary>
public sealed class PatchBuildNumberTokenTests : IDisposable
{
    private const string Token = "[_PatchBuildNumber]";
    private const string P01 = @"\\DevTFSBldoaksp\REPL\Ado\SP-Patch\OAK_SP2023R2SP2-P01_20261209.4";
    private const string P02 = @"\\DevTFSBldoaksp\REPL\Ado\SP-Patch\OAK_SP2023R2SP2-P02_20261215.1";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "patch-token-" + Guid.NewGuid().ToString("N")[..8]);

    public PatchBuildNumberTokenTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static PipelineExecutionContext Ctx(bool patchEnabled, string? builds, string? manual = null, string basePath = "")
    {
        var ctx = new PipelineExecutionContext
        {
            WatchItemTag = "SP2023R2SP2P01-Five Nodes",
            Patch = new PipelinePatchSettings(patchEnabled, PatchKeys.Builds, basePath),
        };
        if (builds is not null) ParameterResolver.SetParameter(ctx, PatchKeys.Builds, builds, ParameterRank.PipelinePin);
        if (manual is not null) ParameterResolver.SetParameter(ctx, PatchKeys.BuildNumber, manual, ParameterRank.PipelinePin);
        return ctx;
    }

    // ── resolver ────────────────────────────────────────────────────────

    [Fact]
    public void Resolve_Should_GiveThePatchFolderName_When_OnePatchIsSet() =>
        Assert.Equal("OAK_SP2023R2SP2-P01_20261209.4", ParameterResolver.Resolve(Token, Ctx(true, P01)));

    [Fact]
    public void Resolve_Should_UseTheLastPatch_When_TwoPatchesAreSet() =>
        Assert.Equal("OAK_SP2023R2SP2-P02_20261215.1", ParameterResolver.Resolve(Token, Ctx(true, $"{P01};{P02}")));

    [Fact]
    public void Resolve_Should_DropTheTrailingBackslash_When_ThePathEndsWithOne() =>
        Assert.Equal("OAK_SP2023R2SP2-P01_20261209.4", ParameterResolver.Resolve(Token, Ctx(true, P01 + @"\")));

    [Fact]
    public void Resolve_Should_UseTheFolderName_When_OnlyANameIsSetWithABasePath() =>
        Assert.Equal("OAK_26.0.1_20261207.5",
            ParameterResolver.Resolve(Token, Ctx(true, "OAK_26.0.1_20261207.5", basePath: @"\\DevTFSBldoaksp\REPL\Ado\SP-Patch")));

    [Fact]
    public void DisplayLookup_Should_ResolveTheToken_When_ThePipelinePatches() =>
        Assert.Equal("OAK_SP2023R2SP2-P01_20261209.4",
            TokenDisplay.Resolve(Token, ParameterResolver.DisplayLookup(Ctx(true, P01))).Text);

    [Theory]
    [InlineData("")]
    [InlineData(" ; ")]
    public void Resolve_Should_LeaveTheTokenUnresolved_When_NoPatchBuildIsSet(string builds)
    {
        var ctx = Ctx(true, builds);

        Assert.Equal(Token, ParameterResolver.Resolve(Token, ctx));
        Assert.False(ParameterResolver.TryGetParameter(ctx, PatchKeys.BuildNumber, out _));
    }

    [Fact]
    public void Resolve_Should_KeepTheManualValue_When_OneIsSetByHand() =>
        Assert.Equal("MANUAL_1", ParameterResolver.Resolve(Token, Ctx(true, P01, manual: "MANUAL_1")));

    [Fact]
    public void Resolve_Should_LeaveTheTokenUnresolved_When_ThePipelineDoesNotPatch()
    {
        var ctx = Ctx(false, P01);

        Assert.Equal(Token, ParameterResolver.Resolve(Token, ctx));
        Assert.False(ParameterResolver.TryGetParameter(ctx, PatchKeys.BuildNumber, out _));
    }

    [Fact]
    public void Resolve_Should_UseThePassFolder_When_InsideAnEachPatchStep()
    {
        var ctx = Ctx(true, $"{P01};{P02}");
        var first = PatchPlan.For(ctx.Patch, ctx.Parameters)[0];

        Assert.Equal("OAK_SP2023R2SP2-P01_20261209.4", ParameterResolver.Resolve(Token, ctx.ForPatch(first)));
    }

    // ── Validate All ────────────────────────────────────────────────────

    private WatchItemConfig PatchPipeline(bool patchEnabled, string pipelineEntryJson)
    {
        var file = Path.Combine(_dir, Guid.NewGuid().ToString("N")[..6] + "-pipeline-config.json");
        File.WriteAllText(file, $$"""
            {
              "global": { "_ReleaseName": "SP2023R2SP2", "_BuildNumber": "OAK_SP2023R2SP2_20261201.1", "_DropLocation": "\\\\share\\b" },
              "profiles": { "Sanity": { "_Agent1": "jvgr1" } },
              "pipelines": { "SP2023R2SP2P01-Five Nodes": {{pipelineEntryJson}} }
            }
            """);
        return new WatchItemConfig
        {
            Tag = "SP2023R2SP2P01-Five Nodes",
            Path = @"C:\Drops\x",
            Filter = "*.txt",
            PatchEnabled = patchEnabled,
            Events =
            [
                new EventConfig
                {
                    Type = "Renamed",
                    Children =
                    [
                        new InitializeConfig { Tag = "Init", ParameterFile = file, Profile = "Sanity" },
                        new ActionConfig
                        {
                            Tag = "Run smoke", Type = ActionType.RunRemoteCommand, AgentName = "[_Agent1]",
                            Command = "cmd.exe", Parameters = "/c Run-WASTests.bat [_PatchBuildNumber] Set1",
                        },
                    ],
                },
            ],
        };
    }

    private static PipelineValidation Validate(WatchItemConfig pipeline) =>
        Assert.Single(new PipelineValidator().ValidateAll(new WatchListConfig { WatchItems = [pipeline] }, ValidationMode.Quick).Pipelines);

    private static string Json(string path) => path.Replace(@"\", @"\\");

    [Fact]
    public void LoadForWatchItem_Should_ResolveTheToken_When_ThePipelinePatches()
    {
        var ctx = new PipelineExecutionContext();
        ParameterResolver.LoadForWatchItem(ctx, PatchPipeline(true, $$"""{ "_PatchBuilds": "{{Json(P01)}}" }"""));

        Assert.Equal("OAK_SP2023R2SP2-P01_20261209.4", ParameterResolver.Resolve(Token, ctx));
    }

    [Fact]
    public void ValidateAll_Should_ResolveTheToken_When_APatchIsSet()
    {
        var row = Validate(PatchPipeline(true, $$"""{ "_PatchBuilds": "{{Json(P01)}}" }"""));

        Assert.DoesNotContain(row.Problems, p => p.Token == PatchKeys.BuildNumber);
        var use = Assert.Single(row.Tokens, t => t.Token == PatchKeys.BuildNumber);
        Assert.Equal("OAK_SP2023R2SP2-P01_20261209.4", use.Value);
    }

    [Fact]
    public void ValidateAll_Should_ReportOnlyPatchBuildSet_When_NoPatchIsSet()
    {
        var row = Validate(PatchPipeline(true, "{}"));

        Assert.Contains(row.Problems, p => p.RuleId == RuleIds.PatchBuildSet);
        Assert.DoesNotContain(row.Problems, p => p.Token == PatchKeys.BuildNumber);
    }

    [Fact]
    public void ValidateAll_Should_Warn_When_AManualValueDiffersFromThePatch()
    {
        var row = Validate(PatchPipeline(true, $$"""{ "_PatchBuilds": "{{Json(P01)}}", "_PatchBuildNumber": "OLD_P01" }"""));

        var warn = Assert.Single(row.Problems, p => p.Message.Contains("set by hand", StringComparison.Ordinal));
        Assert.Equal(PreflightStatus.Warn, warn.Severity);
        Assert.Equal(
            "_PatchBuildNumber set by hand (OLD_P01) differs from the patch build (OAK_SP2023R2SP2-P01_20261209.4) - remove the manual value",
            warn.Message);
    }

    [Fact]
    public void ValidateAll_Should_NotWarn_When_TheManualValueMatchesThePatch()
    {
        var row = Validate(PatchPipeline(true,
            $$"""{ "_PatchBuilds": "{{Json(P01)}}", "_PatchBuildNumber": "OAK_SP2023R2SP2-P01_20261209.4" }"""));

        Assert.DoesNotContain(row.Problems, p => p.Message.Contains("set by hand", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidateAll_Should_FailTheToken_When_ThePipelineDoesNotPatch()
    {
        var row = Validate(PatchPipeline(false, $$"""{ "_PatchBuilds": "{{Json(P01)}}" }"""));

        Assert.Contains(row.Problems, p => p.Token == PatchKeys.BuildNumber && p.RuleId == RuleIds.TokenResolves);
    }
}
