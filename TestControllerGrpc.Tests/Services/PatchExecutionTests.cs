using Microsoft.Extensions.Logging.Abstractions;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

/// <summary>Patch passes at run time: RunWhen skip, once-per-patch order, per-patch tokens, exit 3010, [_BuildLabel].</summary>
[Collection("PipelineConcurrency")]
public class PatchExecutionTests
{
    private const string Tag = "Rel";
    private const string Base = @"\\srv\SP-Patch";

    private sealed class RecordingExecutor : PipelineExecutorBase
    {
        public RecordingExecutor(ExecutionSessionManager sessions) : base(sessions, NullLogger.Instance)
        {
            ListPatchInstallers = folder => folder.Contains("NoInstaller")
                ? []
                : [Path.Combine(folder, "SP2023R2SP2_Patch01.exe")];
            LogEntry += e => { lock (Logs) Logs.Add(e.Message); };
        }

        public List<string> Ran { get; } = [];
        public List<string> Logs { get; } = [];
        public Func<string, int> ExitCodeFor { get; set; } = _ => 0;

        protected override Task<bool> ExecuteActionAsync(ActionConfig action, PipelineExecutionContext ctx, CancellationToken ct)
        {
            var resolved = ParameterResolver.ResolveAction(action, ctx);
            lock (Ran) Ran.Add(resolved.Parameters);
            var code = ExitCodeFor(resolved.Parameters);
            return Task.FromResult(AcceptsResult(new ActionResult(code == 0, code, code == 0 ? "" : "exit"), ctx));
        }
    }

    private sealed record Pipeline(RecordingExecutor Executor, ExecutionSessionManager Sessions, EventConfig Event)
    {
        public async Task<ExecutionSession> RunAsync(string patchBuilds, string buildNumber = "B1")
        {
            var ctx = new PipelineExecutionContext { WatchItemTag = Tag };
            ctx.Parameters["_BuildNumber"] = buildNumber;
            if (patchBuilds.Length > 0) ctx.Parameters[PatchKeys.Builds] = patchBuilds;
            await Executor.ExecuteEventTrackedAsync(Tag, Event, ctx, CancellationToken.None);
            return Sessions.GetSession(ctx.SessionId)!;
        }
    }

    /// <summary>A pipeline whose event Refs InstallPatch (one action with <paramref name="parameters"/>), then any extra steps.</summary>
    private static Pipeline Build(bool patchEnabled, string? runWhen, string parameters, params IActionNode[] after)
    {
        var sessions = new ExecutionSessionManager();
        var executor = new RecordingExecutor(sessions);

        var children = new List<IActionNode> { new RefConfig { TemplateID = "InstallPatch", RunWhen = runWhen ?? "" } };
        children.AddRange(after);
        var evt = new EventConfig { Children = children };

        executor.LoadConfig(new WatchListConfig
        {
            Templates =
            [
                new TemplateConfig
                {
                    ID = "InstallPatch",
                    Children = [new ActionConfig { Type = ActionType.RunCommand, Command = "install", Parameters = parameters }],
                },
            ],
            WatchItems = [new WatchItemConfig { Tag = Tag, PatchEnabled = patchEnabled, PatchBuildBasePath = Base, Events = [evt] }],
        });
        return new Pipeline(executor, sessions, evt);
    }

    [Fact]
    public async Task EachPatch_Should_RunOncePerPatchInOrderWithThatPatchsTokens_When_TwoPatchesSelected()
    {
        var p = Build(true, RunWhenValues.EachPatch,
            "\"[_PatchDropLocation]\" \"[_PatchSetup]\" [_PatchIndex]/[_PatchCount] [_PatchBuildNumber]");

        var session = await p.RunAsync("OAK_P01_1;OAK_P02_1");

        Assert.Equal(
        [
            $"\"{Base}\\OAK_P01_1\" \"SP2023R2SP2_Patch01.exe\" 1/2 OAK_P01_1",
            $"\"{Base}\\OAK_P02_1\" \"SP2023R2SP2_Patch01.exe\" 2/2 OAK_P02_1",
        ], p.Executor.Ran);
        Assert.Contains(session.ActionResults, r => r.GroupPath.Contains("Patch 1/2 - OAK_P01_1"));
        Assert.Contains(session.ActionResults, r => r.GroupPath.Contains("Patch 2/2 - OAK_P02_1"));
    }

    [Fact]
    public async Task RunWhen_Should_SkipWithReasonAndContinue_When_PatchingIsOff()
    {
        var p = Build(false, RunWhenValues.EachPatch, "patch",
            new ActionConfig { Type = ActionType.RunCommand, Command = "smoke", Parameters = "smoke" });

        await p.RunAsync("OAK_P01_1");

        Assert.Equal(["smoke"], p.Executor.Ran);
        Assert.Contains(p.Executor.Logs, l => l.Contains("Ref 'InstallPatch' skipped") && l.Contains("patch not selected"));
    }

    [Fact]
    public async Task RunWhen_Should_Skip_When_PatchingIsOnButNoPatchIsSet()
    {
        var p = Build(true, RunWhenValues.AnyPatch, "patch");

        await p.RunAsync("");

        Assert.Empty(p.Executor.Ran);
        Assert.Contains(p.Executor.Logs, l => l.Contains("patch not selected"));
    }

    [Fact]
    public async Task AnyPatch_Should_RunOnce_When_SeveralPatchesSelected()
    {
        var p = Build(true, RunWhenValues.AnyPatch, "report");

        await p.RunAsync("OAK_P01_1;OAK_P02_1");

        Assert.Equal(["report"], p.Executor.Ran);
    }

    [Fact]
    public async Task ExitCode3010_Should_CountAsSuccessWithNote_When_InsideAPatchPass()
    {
        var p = Build(true, RunWhenValues.EachPatch, "[_PatchBuildNumber]");
        p.Executor.ExitCodeFor = _ => PatchPlan.RestartNeededExitCode;

        var session = await p.RunAsync("OAK_P01_1;OAK_P02_1");

        Assert.Equal(2, p.Executor.Ran.Count);
        Assert.All(session.ActionResults, r => Assert.Equal(ActionOutcome.Success, r.Outcome));
        Assert.All(session.ActionResults, r => Assert.Equal(PatchPlan.RestartNeededNote, r.Note));
    }

    [Fact]
    public async Task ExitCode3010_Should_Fail_When_OutsideAPatchPass()
    {
        var p = Build(true, null, "plain");
        p.Executor.ExitCodeFor = _ => PatchPlan.RestartNeededExitCode;

        var session = await p.RunAsync("OAK_P01_1");

        Assert.Contains(session.ActionResults, r => r.Outcome == ActionOutcome.Failed);
    }

    [Fact]
    public async Task EachPatch_Should_StopLaterPatches_When_APassFails()
    {
        var p = Build(true, RunWhenValues.EachPatch, "[_PatchBuildNumber]");
        p.Executor.ExitCodeFor = parameters => parameters == "OAK_P01_1" ? 1 : 0;

        await p.RunAsync("OAK_P01_1;OAK_P02_1");

        Assert.Equal(["OAK_P01_1"], p.Executor.Ran);
        Assert.Contains(p.Executor.Logs, l => l.Contains("later patches are not installed"));
    }

    [Fact]
    public async Task EachPatch_Should_FailThePass_When_FolderHasNoInstaller()
    {
        var p = Build(true, RunWhenValues.EachPatch, "[_PatchSetup]");

        await p.RunAsync("OAK_NoInstaller_1");

        Assert.Empty(p.Executor.Ran);
        Assert.Contains(p.Executor.Logs, l => l.Contains("expected exactly one patch installer"));
    }

    [Fact]
    public async Task BuildLabel_Should_ListThePatches_When_PatchesSelected()
    {
        var p = Build(true, null, "[_BuildLabel]");

        await p.RunAsync("OAK_P01_1;OAK_P02_1", "B7");

        Assert.Equal(["B7 + OAK_P01_1, OAK_P02_1"], p.Executor.Ran);
    }

    [Fact]
    public async Task BuildLabel_Should_BeTheBuildNumber_When_PatchingIsOff()
    {
        var p = Build(false, null, "[_BuildLabel]");

        await p.RunAsync("OAK_P01_1", "B7");

        Assert.Equal(["B7"], p.Executor.Ran);
    }

    [Theory]
    [InlineData(true, "OAK_P01_1, OAK_P02_1", "B7 + OAK_P01_1, OAK_P02_1")]
    [InlineData(false, "", "B7")]
    public async Task Session_Should_RecordThePatchesForHistoryAndMail(bool patchEnabled, string patches, string label)
    {
        var p = Build(patchEnabled, null, "plain");

        var session = await p.RunAsync("OAK_P01_1;OAK_P02_1", "B7");

        Assert.Equal(patches, session.Patches);
        Assert.Equal(label, session.BuildLabel);
    }

    [Fact]
    public void Patches_Should_SurviveARestart_When_TheSessionIsPersisted()
    {
        var file = Path.Combine(Path.GetTempPath(), $"sessions-{Guid.NewGuid():N}.json");
        try
        {
            var first = new ExecutionSessionManager(new EventAggregator(), file);
            var session = first.BeginSession(Tag, "Renamed", new() { ["_BuildNumber"] = "B7" }, []);
            session.Patches = "OAK_P01_1";
            first.CompleteSession(session.SessionId);

            var restored = new ExecutionSessionManager(new EventAggregator(), file).GetLastSession(Tag);

            Assert.Equal("B7 + OAK_P01_1", restored?.BuildLabel);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void GlobalVariables_Should_TreatPatchListAsReleaseScoped()
    {
        Assert.True(GlobalVariablesConfig.IsReleaseScoped(PatchKeys.Builds));
    }

    [Fact]
    public void FindSetup_Should_ReturnNull_When_FolderHasTwoInstallers()
    {
        Assert.Null(PatchPlan.FindSetup(@"\\srv\x", _ => [@"a\A_Patch01.exe", @"a\A_Patch02.exe"]));
    }
}
