using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

/// <summary>Patch build attributes on WatchItem and RunWhen on ActionGroup / Ref: load, save, validate.</summary>
public class PatchBuildXmlTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"PatchBuildXml_{Guid.NewGuid():N}");

    public PatchBuildXmlTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    private const string PatchedXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <WatchList>
          <WatchItem Tag="Rel" Path="C:\T" Filter="Smoke.txt" PatchEnabled="true" PatchBuildsField="_MyPatches" PatchBuildBasePath="\\srv\SP-Patch\">
            <Event Type="Renamed" ExecutionType="Sequential">
              <ActionGroup Tag="Stages" ExecutionType="Sequential" RunWhen="AnyPatch">
                <Ref TemplateID="InstallPatch" RunWhen="EachPatch" />
              </ActionGroup>
            </Event>
          </WatchItem>
          <Templates>
            <Template ID="InstallPatch">
              <Action Type="RunCommand" Command="cmd" Parameters="/c echo" />
            </Template>
          </Templates>
        </WatchList>
        """;

    private const string PlainXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <WatchList>
          <WatchItem Tag="Rel" Path="C:\T" Filter="Smoke.txt">
            <Event Type="Renamed" ExecutionType="Sequential">
              <ActionGroup Tag="Stages" ExecutionType="Sequential">
                <Ref TemplateID="InstallSanity" />
              </ActionGroup>
            </Event>
          </WatchItem>
          <Templates>
            <Template ID="InstallSanity">
              <Action Type="RunCommand" Command="cmd" Parameters="/c echo" />
            </Template>
          </Templates>
        </WatchList>
        """;

    private string Write(string xml)
    {
        var path = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.xml");
        File.WriteAllText(path, xml);
        return path;
    }

    private static ActionGroupConfig Stages(WatchItemConfig wi) => (ActionGroupConfig)wi.Events[0].Children[0];

    private static void AssertPatched(WatchItemConfig wi)
    {
        Assert.True(wi.PatchEnabled);
        Assert.Equal("_MyPatches", wi.PatchBuildsField);
        Assert.Equal(@"\\srv\SP-Patch\", wi.PatchBuildBasePath);
        Assert.Equal(RunWhenValues.AnyPatch, Stages(wi).RunWhen);
        Assert.Equal(RunWhenValues.EachPatch, ((RefConfig)Stages(wi).Children[0]).RunWhen);
    }

    [Fact]
    public void Load_Should_ReadPatchAttributesAndRunWhen_When_Present()
    {
        AssertPatched(WatchListXmlParser.Load(Write(PatchedXml)).WatchItems[0]);
    }

    [Fact]
    public void SaveAndLoad_Should_KeepPatchValues_When_RoundTripped()
    {
        var path = Write(PatchedXml);
        WatchListXmlParser.Save(WatchListXmlParser.Load(path), path);

        AssertPatched(WatchListXmlParser.Load(path).WatchItems[0]);
    }

    [Fact]
    public void SerializeWatchList_Should_KeepPatchValues_When_RoundTripped()
    {
        var xml = WatchListXmlParser.SerializeWatchList(WatchListXmlParser.Load(Write(PatchedXml)));

        AssertPatched(WatchListXmlParser.DeserializeWatchList(xml)!.WatchItems[0]);
    }

    [Fact]
    public void SerializeWatchItem_Should_KeepPatchValues_When_RoundTripped()
    {
        var xml = WatchListXmlParser.SerializeWatchItem(WatchListXmlParser.Load(Write(PatchedXml)).WatchItems[0]);

        AssertPatched(WatchListXmlParser.DeserializeWatchItem(xml)!);
    }

    [Fact]
    public void SerializeWatchItemsToXml_Should_KeepPatchValues_When_Imported()
    {
        var config = WatchListXmlParser.Load(Write(PatchedXml));
        var xml = WatchListXmlParser.SerializeWatchItemsToXml(config.WatchItems, config.Templates);

        AssertPatched(WatchListXmlParser.ParseWatchItemsFromXml(xml).Items[0]);
    }

    [Fact]
    public void Save_Should_WriteNoPatchAttributes_When_PipelineHasNoPatch()
    {
        var path = Write(PlainXml);
        WatchListXmlParser.Save(WatchListXmlParser.Load(path), path);
        var once = File.ReadAllText(path);
        WatchListXmlParser.Save(WatchListXmlParser.Load(path), path);

        Assert.DoesNotContain("Patch", once.Replace("InstallSanity", ""));
        Assert.DoesNotContain("RunWhen", once);
        Assert.Equal(once, File.ReadAllText(path));
    }

    [Fact]
    public void Save_Should_WritePatchEnabledFalse_When_UntickedButValuesKept()
    {
        var path = Write(PatchedXml);
        var config = WatchListXmlParser.Load(path);
        config.WatchItems[0].PatchEnabled = false;
        WatchListXmlParser.Save(config, path);

        var reloaded = WatchListXmlParser.Load(path).WatchItems[0];
        Assert.Contains("PatchEnabled=\"false\"", File.ReadAllText(path));
        Assert.False(reloaded.PatchEnabled);
        Assert.Equal(@"\\srv\SP-Patch\", reloaded.PatchBuildBasePath);
    }

    [Fact]
    public void EffectivePatchBuildsField_Should_DefaultToPatchBuilds_When_FieldNotSet()
    {
        Assert.Equal(PatchKeys.Builds, new WatchItemConfig().EffectivePatchBuildsField);
    }

    [Fact]
    public void Validate_Should_Fail_When_RunWhenIsUnknown()
    {
        var config = WatchListXmlParser.Load(Write(PatchedXml.Replace("RunWhen=\"EachPatch\"", "RunWhen=\"EachPach\"")));

        var errors = WatchListValidator.Validate(config);

        Assert.Contains(errors, e => e.Message.Contains("Unknown RunWhen 'EachPach'"));
        Assert.Equal("EachPach", ((RefConfig)Stages(config.WatchItems[0]).Children[0]).RunWhen);
    }

    [Fact]
    public void Validate_Should_Pass_When_RunWhenIsKnown()
    {
        var errors = WatchListValidator.Validate(WatchListXmlParser.Load(Write(PatchedXml)));

        Assert.DoesNotContain(errors, e => e.Message.Contains("RunWhen"));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("OAK_SP2023R2SP2-P01_20261118.3", 1)]
    [InlineData(" P01 ; ;P02 ", 2)]
    public void SplitBuilds_Should_ReturnOrderedNonBlankFolders_When_Given(string? value, int count)
    {
        var builds = PatchKeys.SplitBuilds(value);

        Assert.Equal(count, builds.Count);
        if (count == 2) Assert.Equal(["P01", "P02"], builds);
    }
}
