using System.Text.Json;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Tests.Preflight;

/// <summary>
/// Token-resolution follow-up: every file/folder token a run uses gets an existence row, including tokens
/// used only inside Ref templates (JVGR22: [_PatchDropLocation], [_PatchInstaller], [_PatchSetup] had none).
/// </summary>
public sealed class PreflightPathTokenTests : IDisposable
{
    private const string Source = @"\\ctl\c$\TestSetup\Install";

    private readonly string _dir = Directory.CreateTempSubdirectory("preflight-paths").FullName;
    private readonly FakeFileSystem _fs = new();

    public PreflightPathTokenTests() => _fs.Existing.Add(Source);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class FakeFileSystem : IPreflightFileSystem
    {
        public HashSet<string> Existing { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Denied { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string Identity => @"TEST\preflight$";
        public PathAccess CheckFile(string path) => Look(path);
        public PathAccess CheckDirectory(string path) => Look(path);
        public double? FreeSpaceGb(string path) => 500;
        public IReadOnlyList<string>? ListFiles(string folder, string pattern) => [];

        private PathAccess Look(string path) =>
            Denied.Contains(path) ? PathAccess.Denied : Existing.Contains(path) ? PathAccess.Exists : PathAccess.Missing;
    }

    private PreflightReport Run(Dictionary<string, string> values, string command, string parameters = "", string runWhen = "", bool patchEnabled = false)
    {
        var global = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["_ReleaseName"] = "SP2023R2SP2",
            ["_InstallFolder"] = Source,
        };
        foreach (var (k, v) in values) global[k] = v;

        var file = Path.Combine(_dir, "params.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new PipelineParameterConfig { Global = global }));

        var config = new WatchListConfig
        {
            WatchItems =
            [
                new WatchItemConfig
                {
                    Tag = "Rel",
                    PatchEnabled = patchEnabled,
                    Events =
                    [
                        new EventConfig
                        {
                            Children =
                            [
                                new InitializeConfig { ParameterFile = file },
                                new RefConfig { TemplateID = "InstallPatch", RunWhen = runWhen },
                            ],
                        },
                    ],
                },
            ],
            Templates =
            [
                new TemplateConfig
                {
                    ID = "InstallPatch",
                    Children = [new ActionConfig { Tag = "Install patch", Type = ActionType.RunRemoteCommand, AgentName = "jvgr1", Command = command, Parameters = parameters }],
                },
            ],
        };

        return new PreflightRunner(_fs, PreflightAgentFacts.Unknown).Run(new PreflightRequest { Config = config, Pipeline = config.WatchItems[0] });
    }

    private static PreflightCheck Row(PreflightReport report, string token)
        => Assert.Single(report.Checks, c => c.Name == $"[{token}]");

    [Fact]
    public void CheckPathTokens_Should_PassFromTheCopySource_When_AnAgentInstallerTokenInsideARefExists()
    {
        _fs.Existing.Add(Source + @"\Patch\Install_WSP_Patch.bat");

        var report = Run(new() { ["_PatchInstaller"] = @"C:\TestSetup\SP2023R2SP2\Patch\Install_WSP_Patch.bat" }, "[_PatchInstaller]");

        var row = Row(report, "_PatchInstaller");
        Assert.Equal(PreflightStatus.Pass, row.Status);
        Assert.Contains("copied from", row.Detail);
    }

    [Fact]
    public void CheckPathTokens_Should_Fail_When_AUncDropLocationUsedByAStepIsMissing()
    {
        var report = Run(new() { ["_PatchDropLocation"] = @"\\srv\SP-Patch\OAK_P01" }, "run.bat", "\"[_PatchDropLocation]\"");

        var row = Row(report, "_PatchDropLocation");
        Assert.Equal(PreflightStatus.Fail, row.Status);
        Assert.False(report.CanRun);
    }

    [Fact]
    public void CheckPathTokens_Should_OnlyWarn_When_AMissingTokenIsAFolderTheRunMayCreate()
    {
        var report = Run(new() { ["_ResultsFolder"] = @"\\srv\Results\B7" }, "run.bat", "\"[_ResultsFolder]\"");

        Assert.Equal(PreflightStatus.Warn, Row(report, "_ResultsFolder").Status);
    }

    [Fact]
    public void CheckPathTokens_Should_WarnNotFail_When_ThePathIsDenied()
    {
        _fs.Denied.Add(@"\\srv\SP-Patch");

        var report = Run(new() { ["_PatchDropLocation"] = @"\\srv\SP-Patch" }, "run.bat", "\"[_PatchDropLocation]\"");

        Assert.Equal(PreflightStatus.Warn, Row(report, "_PatchDropLocation").Status);
    }

    [Fact]
    public void CheckPathTokens_Should_SayNotChecked_When_AnAgentPathIsOutsideTheCopyRoot()
    {
        var report = Run(new() { ["_ToolPath"] = @"D:\Tools\x.exe" }, "[_ToolPath]");

        Assert.Equal(PreflightStatus.Info, Row(report, "_ToolPath").Status);
    }

    [Fact]
    public void CheckPathTokens_Should_SkipPerPatchTokens_When_TheStepRunsOncePerPatch()
    {
        var report = Run(new() { ["_PatchDropLocation"] = @"\\srv\SP-Patch" }, "run.bat", "\"[_PatchDropLocation]\"",
            RunWhenValues.EachPatch, patchEnabled: true);

        Assert.DoesNotContain(report.Checks, c => c.Name == "[_PatchDropLocation]");
    }

    [Fact]
    public void CheckPathTokens_Should_IgnoreSkippedPatchSteps_When_PatchingIsOff()
    {
        var report = Run(new() { ["_PatchInstaller"] = @"\\srv\missing.bat" }, "[_PatchInstaller]", runWhen: RunWhenValues.EachPatch);

        Assert.DoesNotContain(report.Checks, c => c.Name == "[_PatchInstaller]");
    }

    [Theory]
    [InlineData("_PatchInstaller", true)]
    [InlineData("_PatchSetup", true)]
    [InlineData("_BinariesFolder", true)]
    [InlineData("_WatchPath", true)]
    [InlineData("_PatchDropLocation", true)]
    [InlineData("_PatchResponse", true)]
    [InlineData("_BuildNumber", false)]
    [InlineData("_Agent1", false)]
    public void IsPathToken_Should_MatchTheAgreedNameEndings(string key, bool expected)
        => Assert.Equal(expected, PreflightRunner.IsPathToken(key));
}
