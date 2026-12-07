using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Preflight;

public sealed class ValidateAllCliTests : IDisposable
{
    private const string Secret = "hunter2xyz";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "validate-cli-" + Guid.NewGuid().ToString("N")[..8]);

    public ValidateAllCliTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>One pipeline named SP2026-Smoke, whose parameter file says <paramref name="release"/>.</summary>
    private string WatchList(string release, string parameters = "[_DropLocation] [_VCloudPassword]")
    {
        var json = Path.Combine(_dir, "SP2026-pipeline-config.json");
        File.WriteAllText(json, $$"""
            {
              "global": { "_ReleaseName": "{{release}}", "_BuildNumber": "OAK_1", "_DropLocation": "\\\\share\\b", "_VCloudPassword": "{{Secret}}" },
              "profiles": { "Sanity": { "_Agent1": "jvgr1" } },
              "pipelines": { "SP2026-Smoke": {} }
            }
            """);
        var xml = Path.Combine(_dir, "WatchList.xml");
        File.WriteAllText(xml, $"""
            <WatchList>
              <WatchItem Tag="SP2026-Smoke" Path="C:\Triggers\A" Filter="a.txt">
                <Event Type="Renamed" ExecutionType="Sequential">
                  <Initialize Tag="Init" ParameterFile="{json}" Profile="Sanity" />
                  <Action Tag="Install" Type="RunRemoteCommand" AgentName="[_Agent1]" Command="run.bat" Parameters="{parameters}" />
                </Event>
              </WatchItem>
            </WatchList>
            """);
        return xml;
    }

    private static (int Code, string Output) Run(params string[] args)
    {
        var output = new StringWriter();
        var code = ValidateAllCli.Run(["--validate-all", .. args], output);
        return (code, output.ToString());
    }

    [Fact]
    public void Run_Should_ReturnZero_When_EveryPipelineIsReady()
    {
        var (code, output) = Run("--watchlist", WatchList("SP2026"));

        Assert.True(code == 0, output);
        Assert.Contains("1 ready", output);
        Assert.Contains("Exit code 0", output);
    }

    [Fact]
    public void Run_Should_ReturnOne_When_OnlyWarningsRemain()
    {
        var (code, output) = Run("--watchlist", WatchList("SP2025"));

        Assert.True(code == 1, output);
        Assert.Contains("WARN", output);
    }

    [Fact]
    public void Run_Should_ReturnTwo_When_APipelineIsBlocked()
    {
        var (code, output) = Run("--watchlist", WatchList("SP2026", parameters: "[_PatchDropLocation]"));

        Assert.True(code == 2, output);
        Assert.Contains("FAIL", output);
        Assert.Contains("[_PatchDropLocation]", output);
    }

    [Theory]
    [InlineData]
    [InlineData("--watchlist")]
    [InlineData("--watchlist", "x.xml", "--bogus")]
    public void Run_Should_ReturnThreeWithUsage_When_ArgumentsAreWrong(params string[] args)
    {
        var (code, output) = Run(args);

        Assert.Equal(ValidateAllCli.CouldNotValidate, code);
        Assert.Contains("Usage:", output);
    }

    [Fact]
    public void Run_Should_ReturnThree_When_TheWatchListDoesNotExist()
    {
        var (code, output) = Run("--watchlist", Path.Combine(_dir, "missing.xml"));

        Assert.Equal(ValidateAllCli.CouldNotValidate, code);
        Assert.Contains("WatchList not found", output);
    }

    [Fact]
    public void Run_Should_WriteAMarkdownReportWithoutSecrets_When_ReportIsGiven()
    {
        var report = Path.Combine(_dir, "out", "validate.md");

        var (code, output) = Run("--watchlist", WatchList("SP2026"), "--report", report);

        Assert.True(code == 0, output);
        var markdown = File.ReadAllText(report);
        Assert.StartsWith("# Validate All Pipelines", markdown);
        Assert.Contains("| OK | SP2026-Smoke |", markdown);
        Assert.DoesNotContain(Secret, markdown);
        Assert.DoesNotContain(Secret, output);
    }

    [Fact]
    public void Run_Should_SayLiveChecksDidNotRun_When_FullIsAskedFromTheCommandLine()
    {
        var (code, output) = Run("--watchlist", WatchList("SP2026"), "--full");

        Assert.True(code == 0, output);
        Assert.Contains("Live checks are not available", output);
    }

    [Fact]
    public void Run_Should_ReadTheGivenFolder_When_ParametersPointsAwayFromTheLiveRoot()
    {
        var source = Path.Combine(RepoRoot(), "TestControllerGrpc.Tests", "Fixtures", "Fleet10");
        var parameters = Path.Combine(_dir, "Parameters");
        foreach (var file in Directory.EnumerateFiles(Path.Combine(source, "Parameters"), "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(parameters, Path.GetRelativePath(Path.Combine(source, "Parameters"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // The fixture carries a marker instead of passwords; give them a value like the live files have.
            File.WriteAllText(target, File.ReadAllText(file).Replace("(fixture - not a real password)", "fixture-secret-1"));
        }

        var (code, output) = Run("--watchlist", Path.Combine(source, "WatchList.xml"), "--parameters", parameters);

        // Fleet-10 as on JVGR22 (2026-12-07): every pipeline ready, SP2026P01 included now that its patch is set.
        Assert.True(code == 0, output);
        Assert.Contains("10 pipelines - 10 ready - 0 warning - 0 blocked", output);
        Assert.Contains("(10 path(s))", output);
    }

    [Fact]
    public void GlobalVariablesFileFor_Should_FollowTheParametersFolder_When_TheFileIsUnderTheLiveRoot()
    {
        var withFolder = new ValidateAllCliOptions("w.xml", @"D:\release\Parameters", Full: false, Report: null);
        var without = withFolder with { Parameters = null };

        Assert.Equal(@"D:\release\Parameters\GlobalVariables.json", ValidateAllCli.GlobalVariablesFileFor(withFolder, null));
        Assert.Equal(TestControllerGrpc.Models.GlobalVariablesConfig.DefaultPath, ValidateAllCli.GlobalVariablesFileFor(without, null));
        Assert.Equal(@"E:\other\gv.json", ValidateAllCli.GlobalVariablesFileFor(withFolder, @"E:\other\gv.json"));
    }

    [Fact]
    public void IsRequested_Should_OnlyMatchTheSwitch_When_ArgumentsArePassed()
    {
        Assert.True(ValidateAllCli.IsRequested(["--VALIDATE-ALL"]));
        Assert.False(ValidateAllCli.IsRequested([]));
        Assert.False(ValidateAllCli.IsRequested(["--validate"]));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TestAgentSolution.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
