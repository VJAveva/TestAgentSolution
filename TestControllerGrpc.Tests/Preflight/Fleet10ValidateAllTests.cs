using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Preflight;

/// <summary>
/// Acceptance against the real Fleet-10 WatchList and its three release files, refreshed from JVGR22 on 2026-12-07
/// (passwords replaced by <see cref="FixtureMarker"/>). Each test repoints the Initialize paths at a temp copy.
/// </summary>
public sealed class Fleet10ValidateAllTests : IDisposable
{
    private const string LiveParameters = @"C:\TestControllerService\Parameters\";
    private const string Placeholder = "<copy from current file on JVGR22>";
    private const string FixtureMarker = "(fixture - not a real password)";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fleet10-" + Guid.NewGuid().ToString("N")[..8]);

    public Fleet10ValidateAllTests()
    {
        var source = Path.Combine(RepoRoot(), "TestControllerGrpc.Tests", "Fixtures", "Fleet10");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(_dir, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        var watchList = Path.Combine(_dir, "WatchList.xml");
        var xml = File.ReadAllText(watchList);
        Assert.Contains(LiveParameters, xml);
        File.WriteAllText(watchList, xml.Replace(LiveParameters, Path.Combine(_dir, "Parameters") + Path.DirectorySeparatorChar));
        FillPasswords("fixture-secret-1");
    }

    /// <summary>The committed fixture carries a marker instead of passwords; the live files carry real ones.</summary>
    private void FillPasswords(string value)
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_dir, "Parameters"), "*-pipeline-config.json", SearchOption.AllDirectories))
            File.WriteAllText(file, File.ReadAllText(file).Replace(FixtureMarker, value));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TestAgentSolution.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private ValidateAllResult Validate() =>
        new PipelineValidator().ValidateAll(WatchListXmlParser.Load(Path.Combine(_dir, "WatchList.xml")), ValidationMode.Quick);

    [Fact]
    public void ValidateAll_Should_MarkEveryPipelineReady_When_RunOnTheLiveFleet10()
    {
        var result = Validate();

        Assert.True(result.Count(PipelineReadiness.Ok) == 10, result.ToPlainText());
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void ValidateAll_Should_BlockOnlyThePatchPipelinesWithoutAPatch_When_TheSP2026PatchIsCleared()
    {
        var file = Path.Combine(_dir, "Parameters", "SP2026", "SP2026-pipeline-config.json");
        var json = File.ReadAllText(file);
        var cleared = System.Text.RegularExpressions.Regex.Replace(json, @"""_PatchBuilds"":\s*""[^""]*""", "\"_PatchBuilds\": \"\"");
        Assert.NotEqual(json, cleared);
        File.WriteAllText(file, cleared);

        var result = Validate();
        var report = result.ToPlainText();

        Assert.True(result.Pipelines.Count == 10, report);
        Assert.True(result.Count(PipelineReadiness.Ok) == 8, report);
        Assert.Equal(
            ["SP2026P01-Five Nodes", "SP2026P01-WARM Setup"],
            result.Pipelines.Where(p => p.Status == PipelineReadiness.Fail).Select(p => p.Tag).OrderBy(t => t));
        Assert.All(result.Pipelines.Where(p => p.Status == PipelineReadiness.Fail), p =>
            Assert.Single(p.Problems, x => x.Severity == PreflightStatus.Fail && x.Message.Contains("_PatchBuilds")
                                           && x.RuleId == RuleIds.PatchBuildSet));
        Assert.DoesNotContain(result.Pipelines.SelectMany(p => p.Problems), p => p.Message.StartsWith("Release in parameter file", StringComparison.Ordinal));
        Assert.Equal(2, result.ExitCode);
    }

    [Fact]
    public void ValidateAll_Should_FailEveryPipelineUsingAKey_When_ItIsRemovedFromAReleaseFile()
    {
        var file = Path.Combine(_dir, "Parameters", "SP2026R2", "SP2026R2-pipeline-config.json");
        var json = File.ReadAllText(file);
        var trimmed = System.Text.RegularExpressions.Regex.Replace(json, @"\s*""_SetupFolder"":\s*""[^""]*"",", "");
        Assert.NotEqual(json, trimmed);
        File.WriteAllText(file, trimmed);

        var result = Validate();

        foreach (var tag in new[] { "SP2026R2-Five Nodes", "SP2026R2-WARM Setup" })
        {
            var row = Assert.Single(result.Pipelines, p => p.Tag == tag);
            Assert.Equal(PipelineReadiness.Fail, row.Status);
            var problem = Assert.Single(row.Problems, p => p.Token == "_SetupFolder");
            Assert.StartsWith("[_SetupFolder] unresolved - used by '", problem.Message);
            Assert.Equal(RuleIds.TokenResolves, problem.RuleId);
            Assert.NotEmpty(problem.Steps);
        }
        Assert.All(result.Pipelines.Where(p => !p.Tag.StartsWith("SP2026R2-", StringComparison.Ordinal)),
            p => Assert.DoesNotContain(p.Problems, x => x.Token == "_SetupFolder"));
    }

    [Fact]
    public void ValidateAll_Should_NeverShowAPassword_When_RunOnFleet10()
    {
        var result = Validate();

        Assert.DoesNotContain("fixture-secret-1", result.ToPlainText());
        Assert.All(result.Pipelines.SelectMany(p => p.Tokens).Where(t => t.Token.Contains("Password")),
            t => Assert.Equal(SecurityRedactor.Redacted, t.Value));
    }

    [Fact]
    public void ValidateAll_Should_FailEveryRevertingPipeline_When_ThePasswordIsStillAPlaceholder()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_dir, "Parameters"), "*-pipeline-config.json", SearchOption.AllDirectories))
            File.WriteAllText(file, File.ReadAllText(file).Replace("fixture-secret-1", Placeholder));

        var result = Validate();

        Assert.All(result.Pipelines, row =>
        {
            Assert.Equal(PipelineReadiness.Fail, row.Status);
            var problem = Assert.Single(row.Problems, p => p.Message.StartsWith("[_RcloudPassword]: still has placeholder text - used by 'Revert ", StringComparison.Ordinal));
            Assert.Equal(PreflightStatus.Fail, problem.Severity);
            Assert.Equal(RuleIds.NoPlaceholder, problem.RuleId);
        });
        Assert.DoesNotContain(Placeholder, result.ToPlainText());
    }

    private void EditWatchList(string from, string to)
    {
        var path = Path.Combine(_dir, "WatchList.xml");
        var xml = File.ReadAllText(path);
        Assert.Contains(from, xml);
        File.WriteAllText(path, xml.Replace(from, to));
    }

    private PipelineValidation Row(ValidateAllResult result, string tag) => Assert.Single(result.Pipelines, p => p.Tag == tag);

    [Fact]
    public void ValidateAll_Should_TagTemplateExists_When_ARefNamesAnUnknownTemplate()
    {
        EditWatchList("<Ref TemplateID=\"WarmUseCase\" />", "<Ref TemplateID=\"WarmUseCaseX\" />");

        var row = Row(Validate(), "SP2026R2-WARM Setup");

        Assert.Contains(row.Problems, p => p.RuleId == RuleIds.TemplateExists && p.Message.Contains("WarmUseCaseX"));
    }

    [Fact]
    public void ValidateAll_Should_TagTagUnique_When_TwoPipelinesShareATriggerFile()
    {
        EditWatchList("Filter=\"WarmSetup.txt\" Tag=\"SP2026-WARM Setup\"", "Filter=\"FiveNodes.txt\" Tag=\"SP2026-WARM Setup\"");

        var row = Row(Validate(), "SP2026-WARM Setup");

        Assert.Contains(row.Problems, p => p.RuleId == RuleIds.TagUnique && p.Message.StartsWith("Trigger Path + Filter collides", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidateAll_Should_TagParamFileExists_When_TheReleaseFileIsMissing()
    {
        File.Delete(Path.Combine(_dir, "Parameters", "SP2026R2", "SP2026R2-pipeline-config.json"));

        var row = Row(Validate(), "SP2026R2-Five Nodes");

        Assert.Contains(row.Problems, p => p.RuleId == RuleIds.ParamFileExists && p.Severity == PreflightStatus.Fail);
    }

    [Fact]
    public void ValidateAll_Should_TagReleasePatchSupported_When_ThePatchInstallerIsNotSet()
    {
        var file = Path.Combine(_dir, "Parameters", "SP2026", "SP2026-pipeline-config.json");
        var json = File.ReadAllText(file);
        var trimmed = System.Text.RegularExpressions.Regex.Replace(json, @"\s*""_PatchInstaller"":\s*""[^""]*"",", "");
        Assert.NotEqual(json, trimmed);
        File.WriteAllText(file, trimmed);

        var row = Row(Validate(), "SP2026P01-Five Nodes");

        Assert.Contains(row.Problems, p => p.RuleId == RuleIds.ReleasePatchSupported && p.Message.Contains("[_PatchInstaller] is not set"));
    }
}
