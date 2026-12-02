using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Preflight;

/// <summary>A value nobody filled in (&lt;...&gt; template text, or empty) must block the run before a step uses it.</summary>
public sealed class PlaceholderValueTests : IDisposable
{
    private const string Placeholder = "<copy from current file on JVGR22>";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "placeholder-" + Guid.NewGuid().ToString("N")[..8]);

    public PlaceholderValueTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private WatchListConfig Config(string password, string? unused = null)
    {
        var global = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["_ReleaseName"] = "SP2026", ["_BuildNumber"] = "OAK_1", ["_DropLocation"] = @"\\share\b",
            ["_RcloudUser"] = "svc", ["_RcloudPassword"] = password,
        };
        if (unused is not null) global["_UnusedSecret"] = unused;
        var file = Path.Combine(_dir, "SP2026-pipeline-config.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new { global, profiles = new { Sanity = new { } }, pipelines = new { } }));

        return new WatchListConfig
        {
            WatchItems =
            [
                new WatchItemConfig
                {
                    Tag = "SP2026-Smoke", Path = @"C:\Triggers\A", Filter = "a.txt",
                    Events =
                    [
                        new EventConfig
                        {
                            Type = "Renamed",
                            Children =
                            [
                                new InitializeConfig { Tag = "Init", ParameterFile = file, Profile = "Sanity" },
                                Revert("Revert jvgr1"),
                                Revert("Revert jvgr2"),
                            ],
                        },
                    ],
                },
            ],
        };
    }

    private static ActionConfig Revert(string tag) => new()
    {
        Tag = tag, Type = ActionType.RunRemoteCommand, AgentName = "jvgr1",
        Command = "cmd", Parameters = "/c RevertRcloudMachine.bat Pool jvgr1",
        SecretEnv = "RCLOUD_USER=[_RcloudUser];RCLOUD_PASSWORD=[_RcloudPassword]",
    };

    /// <summary>The placeholder check is static; touching a disk here would be a bug.</summary>
    private sealed class NoDisk : IPreflightFileSystem
    {
        public string Identity => "test";
        public PathAccess CheckFile(string path) => throw new InvalidOperationException(path);
        public PathAccess CheckDirectory(string path) => throw new InvalidOperationException(path);
        public double? FreeSpaceGb(string path) => throw new InvalidOperationException(path);
    }

    private static PreflightReport Preflight(WatchListConfig config) =>
        new PreflightRunner(new NoDisk(), PreflightAgentFacts.Unknown).Run(new PreflightRequest
        {
            Config = config, Pipeline = config.WatchItems[0], Scope = PreflightScope.Pipeline, StaticOnly = true,
        });

    [Theory]
    [InlineData(Placeholder, "still has placeholder text")]
    [InlineData("<password>", "still has placeholder text")]
    [InlineData("", "is empty")]
    [InlineData("   ", "is empty")]
    public void Preflight_Should_FailTheToken_When_AStepUsesAValueNobodyFilledIn(string password, string expected)
    {
        var report = Preflight(Config(password));

        var check = Assert.Single(report.Checks, c => c.Name == "[_RcloudPassword]");
        Assert.Equal(PreflightStatus.Fail, check.Status);
        Assert.Equal($"{expected} - used by 'Revert jvgr1' (+1).", check.Detail);
        Assert.False(report.CanRun);
    }

    [Fact]
    public void Preflight_Should_Pass_When_TheValueIsReal()
    {
        var report = Preflight(Config("s3cret-value"));

        Assert.DoesNotContain(report.Checks, c => c.Name == "[_RcloudPassword]");
        Assert.DoesNotContain("s3cret-value", report.ToPlainText());
    }

    [Fact]
    public void Preflight_Should_IgnoreAPlaceholder_When_NoStepUsesTheKey()
    {
        var report = Preflight(Config("s3cret-value", unused: Placeholder));

        Assert.DoesNotContain(report.Checks, c => c.Name == "[_UnusedSecret]");
    }

    [Fact]
    public void Preflight_Should_NeverPrintThePlaceholderText_When_Failing()
    {
        var text = Preflight(Config(Placeholder)).ToPlainText();

        Assert.Contains("[_RcloudPassword]", text);
        Assert.DoesNotContain("copy from current file", text);
    }

    [Fact]
    public void ValidateAll_Should_ReportThePlaceholderOnce_When_APipelineUsesIt()
    {
        var row = Assert.Single(new PipelineValidator().ValidateAll(Config(Placeholder)).Pipelines);

        Assert.Equal(PipelineReadiness.Fail, row.Status);
        var problem = Assert.Single(row.Problems, p => p.Message.Contains("_RcloudPassword"));
        Assert.Equal("[_RcloudPassword]: still has placeholder text - used by 'Revert jvgr1' (+1).", problem.Message);
    }

    [Theory]
    [InlineData(Placeholder, true)]
    [InlineData(" <x> ", true)]
    [InlineData("<", false)]
    [InlineData("a<b>", false)]
    [InlineData("", false)]
    [InlineData("real", false)]
    public void IsPlaceholderText_Should_MatchOnlyAngleBracketedText(string value, bool expected)
    {
        Assert.Equal(expected, ParameterResolver.IsPlaceholderText(value));
    }

    [Fact]
    public async Task Executor_Should_NeverStartTheStep_When_ACredentialIsStillAPlaceholder()
    {
        var dispatcher = new Mock<IAgentGrpcDispatcher>(MockBehavior.Strict);
        var sessions = new ExecutionSessionManager();
        var cfg = new BuildResultsConfig();
        var executor = new ActionPipelineExecutor(dispatcher.Object, sessions, NullLogger<ActionPipelineExecutor>.Instance,
            new TrxResultsParser(), new BuildResultsAggregator(cfg), new BuildReportHtmlGenerator(cfg), cfg);
        var template = new TemplateConfig { ID = "RevertSanity", Children = [Revert("Revert jvgr1")] };
        var ctx = new PipelineExecutionContext();
        ParameterResolver.SetParameter(ctx, "_RcloudUser", "svc", ParameterRank.Global);
        ParameterResolver.SetParameter(ctx, "_RcloudPassword", Placeholder, ParameterRank.Global);

        await executor.ExecuteTemplateTrackedAsync("Template:RevertSanity", template, ctx, CancellationToken.None);

        var result = sessions.GetHistory(10).SelectMany(s => s.ActionResults).Single();
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Contains("[_RcloudPassword] still have placeholder text", result.ErrorMessage);
        Assert.DoesNotContain("copy from current file", result.ErrorMessage);
        dispatcher.VerifyNoOtherCalls(); // strict: any dispatch would have thrown
    }
}
