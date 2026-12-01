using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Tests.Preflight;

public sealed class PipelineValidatorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "validate-all-" + Guid.NewGuid().ToString("N")[..8]);

    public PipelineValidatorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Config(string json)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N")[..6] + "-pipeline-config.json");
        File.WriteAllText(path, json);
        return path;
    }

    private const string GoodJson = """
        {
          "global": { "_ReleaseName": "SP2026", "_BuildNumber": "OAK_SP2026_20261130.1", "_DropLocation": "\\\\share\\builds\\SP2026", "_VCloudPassword": "hunter2xyz" },
          "profiles": { "Sanity": { "_Agent1": "jvgr1" } },
          "pipelines": { "SP2026-Smoke": {} }
        }
        """;

    private static WatchItemConfig Pipeline(string tag, string parameterFile, string profile, params IActionNode[] steps)
    {
        var children = new List<IActionNode> { new InitializeConfig { Tag = "Init", ParameterFile = parameterFile, Profile = profile } };
        children.AddRange(steps);
        return new WatchItemConfig
        {
            Tag = tag,
            Path = $@"C:\Drops\{tag}",
            Filter = "*.txt",
            Events = [new EventConfig { Type = "Renamed", Children = children }],
        };
    }

    private static ActionConfig Remote(string tag, string parameters) => new()
    {
        Tag = tag, Type = ActionType.RunRemoteCommand, AgentName = "[_Agent1]", Command = "run.bat", Parameters = parameters,
    };

    private static ValidateAllResult Quick(params WatchItemConfig[] pipelines) =>
        Quick(new WatchListConfig { WatchItems = pipelines.ToList() });

    private static ValidateAllResult Quick(WatchListConfig config) =>
        new PipelineValidator().ValidateAll(config, ValidationMode.Quick);

    [Fact]
    public void ValidateAll_Should_ReportReady_When_EveryTokenResolves()
    {
        var result = Quick(Pipeline("SP2026-Smoke", Config(GoodJson), "Sanity", Remote("Install build", "[_DropLocation] [_BuildNumber]")));

        var row = Assert.Single(result.Pipelines);
        Assert.Equal(PipelineReadiness.Ok, row.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains(row.Tokens, t => t.Token == "_DropLocation" && t.SourceLayer == "Global" && t.UsedBy.Contains("Install build"));
        Assert.Equal("No trigger - using saved build OAK_SP2026_20261130.1.", row.BuildNote);
    }

    [Fact]
    public void ValidateAll_Should_NameTheStep_When_ATokenIsUnresolved()
    {
        var result = Quick(Pipeline("SP2026-Smoke", Config(GoodJson), "Sanity",
            Remote("Install patch on jvgr1", "[_PatchDropLocation]"), Remote("Install patch on jvgr2", "[_PatchDropLocation]")));

        var row = Assert.Single(result.Pipelines);
        Assert.Equal(PipelineReadiness.Fail, row.Status);
        var problem = Assert.Single(row.Problems, p => p.Token == "_PatchDropLocation");
        Assert.Equal("[_PatchDropLocation] unresolved - used by 'Install patch on jvgr1' (+1)", problem.Message);
        Assert.Equal(["Install patch on jvgr1", "Install patch on jvgr2"], problem.Steps);
        Assert.Equal(2, result.ExitCode);
    }

    [Fact]
    public void ValidateAll_Should_ReportOneError_When_TheParameterFileIsInvalidJson()
    {
        var result = Quick(Pipeline("SP2026-Smoke", Config("{ not json"), "Sanity",
            Remote("A", "[_DropLocation]"), Remote("B", "[_Other]")));

        var row = Assert.Single(result.Pipelines);
        Assert.Equal(PipelineReadiness.Fail, row.Status);
        Assert.Single(row.Problems, p => p.Severity == PreflightStatus.Fail);
        Assert.DoesNotContain(row.Problems, p => p.Token is not null);
    }

    [Fact]
    public void ValidateAll_Should_Fail_When_TheProfileIsMissing()
    {
        var result = Quick(Pipeline("SP2026-Smoke", Config(GoodJson), "Warm", Remote("A", "[_DropLocation]")));

        var row = Assert.Single(result.Pipelines);
        Assert.Equal(PipelineReadiness.Fail, row.Status);
        Assert.Contains(row.Problems, p => p.Severity == PreflightStatus.Fail && p.Message.Contains("Warm"));
    }

    [Fact]
    public void ValidateAll_Should_Fail_When_ARefNamesAMissingTemplate()
    {
        var result = Quick(Pipeline("SP2026-Smoke", Config(GoodJson), "Sanity", new RefConfig { TemplateID = "Gone" }));

        Assert.Contains(Assert.Single(result.Pipelines).Problems,
            p => p.Severity == PreflightStatus.Fail && p.Message.Contains("unknown template 'Gone'"));
    }

    [Fact]
    public void ValidateAll_Should_Fail_When_APatchPipelineHasNoPatchBuild()
    {
        var pipeline = Pipeline("SP2026-Smoke", Config(GoodJson), "Sanity", Remote("A", "[_DropLocation]"));
        pipeline.PatchEnabled = true;

        var row = Assert.Single(Quick(pipeline).Pipelines);

        Assert.Equal(PipelineReadiness.Fail, row.Status);
        Assert.Contains(row.Problems, p => p.Message.Contains("no patch build set"));
    }

    [Fact]
    public void ValidateAll_Should_NeverShowASecret_When_APipelineUsesOne()
    {
        var result = Quick(Pipeline("SP2026-Smoke", Config(GoodJson), "Sanity", Remote("Revert", "jvgr1 [_VCloudPassword]")));

        var row = Assert.Single(result.Pipelines);
        Assert.Equal(TestControllerGrpc.Services.SecurityRedactor.Redacted,
            Assert.Single(row.Tokens, t => t.Token == "_VCloudPassword").Value);
        Assert.DoesNotContain("hunter2xyz", result.ToPlainText());
        Assert.DoesNotContain(row.Problems, p => p.Message.Contains("hunter2xyz"));
    }

    [Fact]
    public void ValidateAll_Should_FailBoth_When_TwoPipelinesShareATrigger()
    {
        var file = Config(GoodJson);
        var a = Pipeline("SP2026-Smoke", file, "Sanity", Remote("A", "[_DropLocation]"));
        var b = Pipeline("SP2026-Other", file, "Sanity", Remote("B", "[_DropLocation]"));
        b.Path = a.Path;

        var result = Quick(a, b);

        Assert.All(result.Pipelines, row =>
        {
            Assert.Equal(PipelineReadiness.Fail, row.Status);
            Assert.Contains(row.Problems, p => p.Message.Contains("collides"));
        });
    }

    [Fact]
    public void ValidateAll_Should_Warn_When_TheReleaseDiffersFromThePipelineName()
    {
        var row = Assert.Single(Quick(Pipeline("SP2026R2-Smoke", Config(GoodJson), "Sanity", Remote("A", "[_DropLocation]"))).Pipelines);

        Assert.Equal(PipelineReadiness.Warn, row.Status);
        Assert.Contains(row.Problems, p => p.Message.Contains("'SP2026'") && p.Message.Contains("'SP2026R2'"));
    }

    [Fact]
    public void ValidateAll_Should_Warn_When_NoBuildIsSavedForATriggerToken()
    {
        var json = GoodJson.Replace("\"_BuildNumber\": \"OAK_SP2026_20261130.1\", ", "");
        var row = Assert.Single(Quick(Pipeline("SP2026-Smoke", Config(json), "Sanity", Remote("Install build", "[_BuildNumber]"))).Pipelines);

        Assert.Equal(PipelineReadiness.Warn, row.Status);
        Assert.Contains(row.Problems, p => p.Token == "_BuildNumber" && p.Message.Contains("trigger file"));
        Assert.Equal(1, new ValidateAllResult { Mode = ValidationMode.Quick, Pipelines = { row } }.ExitCode);
    }

    [Fact]
    public void ValidateAll_Should_NotAttributeAnotherPipelinesIssue_When_TagsSharePrefix()
    {
        var file = Config(GoodJson);
        var sp2026 = Pipeline("SP2026", file, "Sanity", Remote("A", "[_DropLocation]"));
        var sp2026R2 = Pipeline("SP2026R2", file, "Sanity", new RefConfig { TemplateID = "Gone" });

        var rows = Quick(sp2026, sp2026R2).Pipelines;

        Assert.DoesNotContain(rows[0].Problems, p => p.Message.Contains("Gone"));
        Assert.Contains(rows[1].Problems, p => p.Message.Contains("Gone"));
    }

    [Theory]
    [InlineData("SP2023R2SP2P01-Five Nodes", "SP2023R2SP2")]
    [InlineData("SP2026P01-WARM Setup", "SP2026")]
    [InlineData("SP2026R2-Five Nodes", "SP2026R2")]
    [InlineData("SP2026R2 - WARM GR Setup", "SP2026R2")]
    [InlineData("Revert 9 Nodes - Install SP2023R2SP2", null)]
    [InlineData("SP2026", null)]
    public void ReleaseFromName_Should_FollowTheNamingConvention_When_ParsingATag(string tag, string? release)
    {
        Assert.Equal(release, PipelineValidator.ReleaseFromName(tag));
    }

    [Fact]
    public void ValidateAll_Should_NotTreatAPrefixAsTheSameRelease_When_FileIsSP2026AndNameIsSP2026R2()
    {
        var row = Assert.Single(Quick(Pipeline("SP2026R2-Smoke", Config(GoodJson), "Sanity", Remote("A", "[_DropLocation]"))).Pipelines);

        Assert.Contains(row.Problems, p => p.Severity == PreflightStatus.Warn && p.Message.Contains("'SP2026R2'"));
    }

    [Fact]
    public void ValidateAll_Should_OnlyNote_When_TheNameDoesNotFollowTheConvention()
    {
        var row = Assert.Single(Quick(Pipeline("Nightly smoke", Config(GoodJson), "Sanity", Remote("A", "[_DropLocation]"))).Pipelines);

        Assert.Equal(PipelineReadiness.Ok, row.Status);
        Assert.Contains(row.Problems, p => p.Severity == PreflightStatus.Info && p.Message.Contains("<Release>[Pnn]-<description>"));
    }

    [Fact]
    public void ValidateAll_Should_Warn_When_ARemoteStepTargetsAnAgentOutsideTheGroup()
    {
        var json = GoodJson.Replace("\"_Agent1\": \"jvgr1\"", "\"_Agent1\": \"jvgr1\", \"_AgentsGroup\": \"\\\"jvgr1,jvgr2\\\"\"");
        var outside = new ActionConfig { Tag = "Copy on warmgr", Type = ActionType.RunRemoteCommand, AgentName = "warmgr", Command = "cmd" };

        var row = Assert.Single(Quick(Pipeline("SP2026-Smoke", Config(json), "Sanity", Remote("Install", "[_DropLocation]"), outside)).Pipelines);

        var problem = Assert.Single(row.Problems, p => p.Message.Contains("_AgentsGroup"));
        Assert.Equal(PreflightStatus.Warn, problem.Severity);
        Assert.Equal("Agent 'warmgr' is not in [_AgentsGroup] - used by 'Copy on warmgr'", problem.Message);
    }

    [Fact]
    public void ValidateAll_Should_RunQuickOnly_When_FullIsRequestedWithoutLiveChecks()
    {
        var result = new PipelineValidator().ValidateAll(
            new WatchListConfig { WatchItems = [Pipeline("SP2026-Smoke", Config(GoodJson), "Sanity", Remote("A", "[_DropLocation]"))] },
            ValidationMode.Full);

        Assert.Equal(ValidationMode.Quick, result.Mode);
        Assert.Contains(result.Notes, n => n.Contains("Quick"));
    }
}
