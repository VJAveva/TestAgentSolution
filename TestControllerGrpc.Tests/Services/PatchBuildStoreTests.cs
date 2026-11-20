using System.Text.Json;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels;

namespace TestControllerGrpc.Tests.Services;

/// <summary>Part 3: Browse Patch / Save Patch to All Pipelines writes, current patches, and the Node Properties mapping.</summary>
public sealed class PatchBuildStoreTests : IDisposable
{
    private const string Release = "SP2023R2SP2";
    private readonly string _dir = Directory.CreateTempSubdirectory("patchstore").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string PipelineConfig(string pipelinesJson = "{}")
    {
        var path = Path.Combine(_dir, $"cfg{Guid.NewGuid():N}.json");
        File.WriteAllText(path, $$"""
            { "global": { "_ReleaseName": "{{Release}}", "_BuildNumber": "B1", "_DropLocation": "\\\\srv\\B1" },
              "profiles": {}, "pipelines": {{pipelinesJson}} }
            """);
        return path;
    }

    private string GlobalVariables(string release)
    {
        var path = Path.Combine(_dir, "GlobalVariables.json");
        File.WriteAllText(path, $$"""{ "Version": 1, "_ReleaseName": "{{release}}", "_BuildNumber": "G1" }""");
        return path;
    }

    private static WatchItemConfig Pipeline(string tag, string paramFile, bool patchEnabled = true) => new()
    {
        Tag = tag,
        PatchEnabled = patchEnabled,
        PatchBuildBasePath = @"\\srv\SP-Patch",
        Events = [new EventConfig { Children = [new InitializeConfig { ParameterFile = paramFile }] }],
    };

    [Fact]
    public void ListFor_Should_SortByNameAndKeepOnlyFolderNames_When_FoldersAreUnderTheBasePath()
    {
        var list = PatchBuildStore.ListFor([@"\\srv\SP-Patch\P02\", @"\\srv\SP-Patch\P01", @"\\other\P00"], @"\\srv\SP-Patch\");

        Assert.Equal(@"\\other\P00;P01;P02", list);
    }

    [Theory]
    [InlineData("SP2023R2SP2_Patch01.exe", "SP2023R2SP2")]
    [InlineData("setup.exe", "")]
    public void ReleaseOfInstaller_Should_ReadTheReleasePrefix_When_NameFollowsThePattern(string installer, string expected)
        => Assert.Equal(expected, PatchBuildStore.ReleaseOfInstaller(installer));

    [Fact]
    public void SaveToPipeline_Should_WriteOnlyThePatchKeyToThePipelineEntry_When_Saved()
    {
        var file = PipelineConfig();

        var result = PatchBuildStore.SaveToPipeline(Pipeline("Rel", file), "P01;P02");

        Assert.True(result.Saved, result.Message);
        var cfg = ParameterResolver.ReadJsonConfig(file)!;
        Assert.Equal("P01;P02", cfg.Pipelines["Rel"][PatchKeys.Builds]);
        Assert.Single(cfg.Pipelines["Rel"]);
        Assert.Equal("B1", cfg.Global["_BuildNumber"]);
    }

    [Fact]
    public void SaveToAll_Should_RefuseAndLeaveTheFile_When_GlobalVariablesAreAnotherRelease()
    {
        var gv = GlobalVariables("SP2026");
        var before = File.ReadAllText(gv);

        var result = PatchBuildStore.SaveToAll(gv, Release, [], "P01", _ => Release);

        Assert.False(result.Saved);
        Assert.Equal(before, File.ReadAllText(gv));
    }

    [Fact]
    public void SaveToAll_Should_WriteThePatchAndListPipelinesNotChanged_When_SameRelease()
    {
        var gv = GlobalVariables(Release);
        var shared = PipelineConfig("""{ "Own": { "_PatchBuilds": "P09" } }""");
        WatchItemConfig[] items =
        [
            Pipeline("Takes", shared),
            Pipeline("Own", shared),
            Pipeline("Off", shared, patchEnabled: false),
            Pipeline("Other", shared),
        ];

        var result = PatchBuildStore.SaveToAll(gv, Release, items, "P01",
            wi => wi.Tag == "Other" ? "SP2026" : Release);

        Assert.True(result.Saved, result.Message);
        var written = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(gv))!;
        Assert.Equal("P01", written[PatchKeys.Builds].GetString());
        Assert.Equal(1, written["Version"].GetInt32());
        Assert.Equal(Release, written["_ReleaseName"].GetString());
        Assert.Equal(["Own (own patch entry)", "Off (patching off)", "Other (other release)"], result.NotChanged);
    }

    [Fact]
    public void CurrentPatches_Should_ShowInstallerSourceAndReleaseMismatch_When_PipelineEntrySetsPatches()
    {
        var file = PipelineConfig("""{ "Rel": { "_PatchBuilds": "P01;P26" } }""");

        var rows = PatchBuildStore.CurrentPatches(Pipeline("Rel", file),
            folder => [Path.Combine(folder, folder.Contains("P26") ? "SP2026_Patch01.exe" : "SP2023R2SP2_Patch01.exe")]);

        Assert.Collection(rows,
            r => { Assert.Equal("SP2023R2SP2_Patch01.exe", r.Installer); Assert.True(r.ReleaseMatches); Assert.Equal("Pipeline", r.Source); },
            r => { Assert.Equal("SP2026", r.Release); Assert.False(r.ReleaseMatches); });
    }

    [Fact]
    public void ApplyToModel_Should_WritePatchSettingsAndRunWhen_When_EditedInNodeProperties()
    {
        var wi = new WatchItemConfig { Tag = "Rel" };
        var group = new ActionGroupConfig { Tag = "G" };
        var reference = new RefConfig { TemplateID = "InstallPatch", RunWhen = RunWhenValues.AnyPatch };

        var wiNode = TreeNodeViewModel.FromWatchItem(wi);
        wiNode.PatchEnabled = true;
        wiNode.PatchBuildBasePath = @"\\srv\SP-Patch";
        wiNode.ApplyToModel();
        var groupNode = TreeNodeViewModel.FromActionGroup(group);
        groupNode.RunWhen = RunWhenValues.EachPatch;
        groupNode.ApplyToModel();
        var refNode = TreeNodeViewModel.FromRef(reference);

        Assert.True(wi.PatchEnabled);
        Assert.Equal(@"\\srv\SP-Patch", wi.PatchBuildBasePath);
        Assert.Equal(RunWhenValues.EachPatch, group.RunWhen);
        Assert.Equal(RunWhenValues.AnyPatch, refNode.RunWhen);
    }
}
