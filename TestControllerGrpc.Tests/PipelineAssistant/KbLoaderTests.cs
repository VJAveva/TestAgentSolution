using TestControllerGrpc.Core.PipelineAssistant;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.PipelineAssistant;

public sealed class KbLoaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kb-" + Guid.NewGuid().ToString("N")[..8]);

    public KbLoaderTests()
    {
        Directory.CreateDirectory(_dir);
        foreach (var file in KbLoader.Files)
            File.Copy(Path.Combine(Repo.KbFolder, file), Path.Combine(_dir, file));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private void Edit(string file, string from, string to)
    {
        var path = Path.Combine(_dir, file);
        var text = File.ReadAllText(path);
        Assert.Contains(from, text);
        File.WriteAllText(path, text.Replace(from, to));
    }

    [Fact]
    public void Load_Should_ReadTheSeed_When_TheRepoKnowledgeBaseIsUsed()
    {
        var kb = KbLoader.Load(Repo.KbFolder);

        Assert.Equal(["Sanity", "Warm", "SPTest"], kb.Pools.Pools.Select(p => p.Name));
        Assert.Equal(["SP2023R2SP2", "SP2026R2", "SP2026"], kb.Releases.Releases.Select(r => r.Name));
        Assert.All(kb.Releases.Releases, r => Assert.True(r.Smoke));
        Assert.Equal(["WarmTestPrep", "RDIUseCase", "WarmUseCase"], kb.Blocks.Tests.Single(t => t.Name == "warm").Templates);
        Assert.False(kb.Blocks.Tests.Single(t => t.Name == "warm").PipelineMail);
        Assert.Equal(7, kb.Rules.Count);
        Assert.Equal(3, kb.Defaults.Learning.PromoteAfter);
    }

    [Fact]
    public void Load_Should_NameTheFileLineAndKey_When_ABlockTemplateIsNotInTheLibrary()
    {
        Edit("blocks.json", "\"Prep{pool}\"", "\"Prepp{pool}\"");

        var ex = Assert.Throws<KbLoadException>(() => KbLoader.Load(_dir));

        Assert.Contains("blocks.json line 8: blocks.prepare.template gives 'PreppSanity' for pool Sanity, which is not in library", ex.Errors);
        Assert.Equal(3, ex.Errors.Count(e => e.Contains("blocks.prepare.template", StringComparison.Ordinal)));
    }

    [Fact]
    public void Load_Should_ReportTheUnknownPool_When_ATestsEntryNamesOne()
    {
        Edit("blocks.json", "\"pools\": [\"Warm\"]", "\"pools\": [\"Wram\"]");

        var ex = Assert.Throws<KbLoadException>(() => KbLoader.Load(_dir));

        Assert.Contains(ex.Errors, e => e.StartsWith("blocks.json line ", StringComparison.Ordinal) && e.EndsWith("tests.warm names unknown pool 'Wram'", StringComparison.Ordinal));
    }

    [Fact]
    public void Load_Should_RejectTheRule_When_ItsIdIsNotAValidateAllRuleId()
    {
        Edit("rules.json", "\"PARAM_FILE_EXISTS\"", "\"PARAM_FILE_EXIST\"");

        var ex = Assert.Throws<KbLoadException>(() => KbLoader.Load(_dir));

        Assert.Contains(ex.Errors, e => e.Contains("rule id 'PARAM_FILE_EXIST' is not a Validate All rule id", StringComparison.Ordinal));
    }

    [Fact]
    public void Load_Should_ReportTheTestTemplate_When_ItIsNotInTheLibrary()
    {
        Edit("blocks.json", "\"templates\": [\"SmokeSanity\"]", "\"templates\": [\"SmokeSanty\"]");

        var ex = Assert.Throws<KbLoadException>(() => KbLoader.Load(_dir));

        Assert.Contains(ex.Errors, e => e.EndsWith("tests.smoke names template 'SmokeSanty', which is not in library", StringComparison.Ordinal));
    }

    [Fact]
    public void Load_Should_GiveTheLine_When_AFileIsNotValidJson()
    {
        Edit("releases.json", "\"patch\": false,", "\"patch\": false,,");

        var ex = Assert.Throws<KbLoadException>(() => KbLoader.Load(_dir));

        var error = Assert.Single(ex.Errors);
        Assert.StartsWith("releases.json line 18: not valid JSON", error);
    }

    [Fact]
    public void LiveCheck_Should_ListTheSPTestTemplatesAndProfiles_When_RunAgainstTheFleet10Fixture()
    {
        var kb = KbLoader.Load(Repo.KbFolder);
        var live = WatchListXmlParser.Load(Path.Combine(Repo.Fleet10Folder, "WatchList.xml"));

        var problems = KbLiveCheck.Run(kb, live.Templates.Select(t => t.ID), Path.Combine(Repo.Fleet10Folder, "Parameters"));

        Assert.Equal(
            [
                "Template 'RevertSPTest' is in blocks.json library but not in the WatchList Library.",
                "Template 'PrepSPTest' is in blocks.json library but not in the WatchList Library.",
                "Template 'InstallSPTest' is in blocks.json library but not in the WatchList Library.",
                "Template 'InstallPatchSPTest' is in blocks.json library but not in the WatchList Library.",
            ],
            problems);
    }

    [Fact]
    public void LiveCheck_Should_NameTheMissingProfile_When_AReleaseFileLacksIt()
    {
        var kb = KbLoader.Load(Repo.KbFolder);
        var parameters = Path.Combine(_dir, "Parameters");
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Repo.Fleet10Folder, "Parameters"), "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(parameters, Path.GetRelativePath(Path.Combine(Repo.Fleet10Folder, "Parameters"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        var sp2026 = Path.Combine(parameters, "SP2026", "SP2026-pipeline-config.json");
        File.WriteAllText(sp2026, File.ReadAllText(sp2026).Replace("\"SPTest\":", "\"SPTst\":"));

        var problems = KbLiveCheck.Run(kb, kb.Blocks.Library, parameters);

        Assert.Equal(["SP2026: profile 'SPTest' (pool SPTest) is missing in 'SP2026-pipeline-config.json'."], problems);
    }
}

internal static class Repo
{
    public static string Root { get; } = FindRoot();
    public static string KbFolder => Path.Combine(Root, "pipelines", "kb");
    public static string Fleet10Folder => Path.Combine(Root, "TestControllerGrpc.Tests", "Fixtures", "Fleet10");
    public static string GoldenFolder => Path.Combine(Root, "TestControllerGrpc.Tests", "PipelineAssistant", "Golden");

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TestAgentSolution.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("TestAgentSolution.sln not found above the test folder.");
    }
}
