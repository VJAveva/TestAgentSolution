using System.Text.Json;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Tests.Preflight;

/// <summary>PatchBuild Part 4: the section 5 patch checks and the argument checks.</summary>
public sealed class PreflightPatchTests : IDisposable
{
    private const string PatchBase = @"\\srv\SP-Patch";
    private const string ProductBase = @"\\srv\SP";
    private static readonly string SetupFolder = Path.Combine("Deliverables", "System Platform");

    private readonly string _dir = Directory.CreateTempSubdirectory("preflight-patch").FullName;
    private readonly FakeFileSystem _fs = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class FakeFileSystem : IPreflightFileSystem
    {
        public HashSet<string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string[]> Installers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> MissingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string Identity => @"TEST\preflight$";
        public PathAccess CheckFile(string path) => MissingFiles.Contains(path) ? PathAccess.Missing : PathAccess.Exists;
        public PathAccess CheckDirectory(string path) => Directories.Contains(path) ? PathAccess.Exists : PathAccess.Missing;
        public double? FreeSpaceGb(string path) => 500;
        public IReadOnlyList<string>? ListFiles(string folder, string pattern) => Installers.TryGetValue(folder, out var f) ? f : [];
    }

    /// <summary>A patch folder under the patch base path holding the given installers.</summary>
    private void PatchFolder(string name, params string[] installers)
    {
        var folder = Path.Combine(PatchBase, name);
        _fs.Directories.Add(folder);
        _fs.Installers[Path.Combine(folder, SetupFolder)] = installers;
    }

    private PreflightReport Run(string patchBuilds, bool patchEnabled = true, string parameters = "\"[_PatchDropLocation]\" \"[_PatchSetup]\"",
        Dictionary<string, string>? global = null)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["_ReleaseName"] = "SP2023R2SP2",
            ["_PatchInstaller"] = @"C:\TestSetup\SP2023R2SP2\Patch\Install_WSP_Patch.bat",
            ["_DropLocation"] = ProductBase + @"\OAK_1",
        };
        foreach (var (k, v) in global ?? []) values[k] = v;

        var file = Path.Combine(_dir, "params.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new PipelineParameterConfig
        {
            Global = values,
            Pipelines = new(StringComparer.OrdinalIgnoreCase) { ["Rel"] = new() { ["_PatchBuilds"] = patchBuilds } },
        }));

        var config = new WatchListConfig
        {
            WatchItems =
            [
                new WatchItemConfig
                {
                    Tag = "Rel", PatchEnabled = patchEnabled, PatchBuildBasePath = PatchBase, BuildBasePath = ProductBase,
                    Events =
                    [
                        new EventConfig
                        {
                            Children =
                            [
                                new InitializeConfig { ParameterFile = file },
                                new RefConfig { TemplateID = "InstallPatch", RunWhen = RunWhenValues.EachPatch },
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
                    Children = [new ActionConfig { Tag = "Install patch", Type = ActionType.RunRemoteCommand, AgentName = "jvgr1", Command = "[_PatchInstaller]", Parameters = parameters }],
                },
            ],
        };

        return new PreflightRunner(_fs, PreflightAgentFacts.Unknown).Run(new PreflightRequest { Config = config, Pipeline = config.WatchItems[0] });
    }

    private static PreflightCheck Single(PreflightReport report, string nameContains)
        => Assert.Single(report.Checks, c => c.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void CheckPatch_Should_PassAndNotFlagPerPassTokens_When_PatchFolderIsValid()
    {
        PatchFolder("P01", "SP2023R2SP2_Patch01.exe");

        var report = Run("P01");

        Assert.Equal(PreflightStatus.Pass, Single(report, "Patch 1/1").Status);
        Assert.Equal(PreflightStatus.Pass, Single(report, "Token resolution").Status);
    }

    [Fact]
    public void CheckPatch_Should_Fail_When_PatchIsOnButNoPatchIsSet()
        => Assert.Contains("no patch build set", Single(Run(""), "_PatchBuilds").Detail);

    [Theory]
    [InlineData(false, new string[0], "does not exist")]
    [InlineData(true, new string[0], "No patch installer")]
    [InlineData(true, new[] { "SP2023R2SP2_Patch01.exe", "SP2023R2SP2_Patch02.exe" }, "exactly one")]
    [InlineData(true, new[] { "SP2026_Patch01.exe" }, "Patch is for SP2026, pipeline release is SP2023R2SP2")]
    public void CheckPatch_Should_Fail_When_PatchFolderIsUnusable(bool folderExists, string[] installers, string expected)
    {
        if (folderExists) PatchFolder("P01", installers);

        var check = Single(Run("P01"), "Patch 1/1");

        Assert.Equal(PreflightStatus.Fail, check.Status);
        Assert.Contains(expected, check.Detail);
    }

    [Fact]
    public void CheckPatch_Should_WarnAboutOrder_When_PatchNumbersGoBackwards()
    {
        PatchFolder("P02", "SP2023R2SP2_Patch02.exe");
        PatchFolder("P01", "SP2023R2SP2_Patch01.exe");

        Assert.Equal(PreflightStatus.Warn, Single(Run("P02;P01"), "Patch order").Status);
    }

    [Fact]
    public void CheckPatch_Should_WarnSwapped_When_PatchListPointsIntoTheProductBasePath()
    {
        var folder = ProductBase + @"\OAK_2";
        _fs.Directories.Add(folder);
        _fs.Installers[Path.Combine(folder, SetupFolder)] = ["SP2023R2SP2_Patch01.exe"];

        Assert.Equal(PreflightStatus.Warn, Single(Run(folder), "Product / patch").Status);
    }

    [Fact]
    public void CheckPatch_Should_ReportSkippedStepsAsInfo_When_PatchingIsOff()
        => Assert.Equal(PreflightStatus.Info, Single(Run("", patchEnabled: false), "Patch").Status);

    [Theory]
    [InlineData("[_Spaced]", true)]
    [InlineData("\"[_Spaced]\"", false)]
    public void CheckArguments_Should_WarnOnlyForUnquotedValuesWithSpaces(string parameters, bool expectWarn)
    {
        var report = Run("", patchEnabled: false, parameters,
            new() { ["_Spaced"] = @"C:\Program Files\x" });

        Assert.Equal(expectWarn, report.Checks.Any(c => c.Name == "[_Spaced]" && c.Status == PreflightStatus.Warn));
    }

    [Fact]
    public void CheckArguments_Should_Warn_When_AUncPathHasADoubledBackslashInside()
    {
        var report = Run("", patchEnabled: false, global: new() { ["_Share"] = @"\\srv\\REPL\\x" });

        Assert.Equal(PreflightStatus.Warn, Single(report, "[_Share]").Status);
        Assert.DoesNotContain(report.Checks, c => c.Name == "[_DropLocation]" && c.Status == PreflightStatus.Warn);
    }

    // ── patch tokens listed like the product tokens ──────────────────────────

    [Fact]
    public void CheckPatch_Should_ListPatchInstallerAsPass_When_ItExistsInTheCopySource()
    {
        const string source = @"\\ctl\c$\TestSetup\Install";
        _fs.Directories.Add(source);
        PatchFolder("P01", "SP2023R2SP2_Patch01.exe");

        var report = Run("P01", parameters: "\"[_PatchDropLocation]\"", global: new() { ["_InstallFolder"] = source });

        var row = Assert.Single(report.Checks, c => c.Name == "[_PatchInstaller]");
        Assert.Equal(PreflightStatus.Pass, row.Status);
        Assert.Contains(source + @"\Patch\Install_WSP_Patch.bat", row.Detail);
    }

    [Fact]
    public void CheckPatch_Should_FailPatchResponse_When_TheResponseFolderIsMissing()
    {
        const string response = @"\\srv\Response\SP2023R2SP2";
        _fs.MissingFiles.Add(response);
        PatchFolder("P01", "SP2023R2SP2_Patch01.exe");

        var report = Run("P01", global: new() { ["_PatchResponse"] = response });

        Assert.Equal(PreflightStatus.Fail, Assert.Single(report.Checks, c => c.Name == "[_PatchResponse]").Status);
    }

    [Fact]
    public void CheckPatch_Should_FailOnceForPatchInstaller_When_ItIsNotSet()
    {
        PatchFolder("P01", "SP2023R2SP2_Patch01.exe");

        var report = Run("P01", global: new() { ["_PatchInstaller"] = "" });

        Assert.Equal(PreflightStatus.Fail, Assert.Single(report.Checks, c => c.Name == "[_PatchInstaller]").Status);
    }
}
