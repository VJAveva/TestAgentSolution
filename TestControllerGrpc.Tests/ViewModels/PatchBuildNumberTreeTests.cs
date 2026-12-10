using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels;
using TestControllerGrpc.ViewModels.Execution;

namespace TestControllerGrpc.Tests.ViewModels;

/// <summary>The tree previews [_PatchBuildNumber] with the run's own resolver, so preview and run agree.</summary>
[Collection("TokenState")]
public sealed class PatchBuildNumberTreeTests : IDisposable
{
    private const string Tag = "SP2023R2SP2P01-Five Nodes";
    private const string P01 = @"\\DevTFSBldoaksp\REPL\Ado\SP-Patch\OAK_SP2023R2SP2-P01_20261209.4";

    public PatchBuildNumberTreeTests() => TreeNodeViewModel.ClearTokenScopes();

    public void Dispose()
    {
        TreeNodeViewModel.ClearTokenScopes();
        TreeNodeViewModel.ClearSessionValues();
    }

    private static void Patching(bool enabled) =>
        TreeNodeViewModel.SetPatchSettings(Tag, new PipelinePatchSettings(enabled, PatchKeys.Builds, ""));

    [Fact]
    public void Describe_Should_ShowThePatchFolderResolved_When_ThePipelineHasAPatch()
    {
        Patching(true);
        TreeNodeViewModel.SetToken(Tag, PatchKeys.Builds, P01, TokenLayer.Pipeline);

        var hit = Assert.Single(TreeNodeViewModel.Describe("[_PatchBuildNumber]", Tag).Tokens);

        Assert.True(hit.IsResolved);
        Assert.Equal("OAK_SP2023R2SP2-P01_20261209.4", hit.Value);
        Assert.Equal(TokenLayer.PatchBuild, hit.Layer);
    }

    [Fact]
    public void Describe_Should_StillResolve_When_TheScopeIsReloadedFromTheParameterFile()
    {
        Patching(true);
        TreeNodeViewModel.SetToken(Tag, PatchKeys.Builds, P01, TokenLayer.Pipeline);

        // What RefreshInitializeTokenScope does after Browse Patch / a parameter-file edit.
        TreeNodeViewModel.ClearTokenScope(Tag);
        TreeNodeViewModel.SetToken(Tag, PatchKeys.Builds, P01.Replace("20261209.4", "20261210.5"), TokenLayer.Pipeline);

        Assert.Equal("OAK_SP2023R2SP2-P01_20261210.5", TreeNodeViewModel.ResolveTokens("[_PatchBuildNumber]", Tag));
    }

    [Fact]
    public void Describe_Should_UseTheRunsPatch_When_ShowingTheValuesARunUsed()
    {
        Patching(true);
        TreeNodeViewModel.SetToken(Tag, PatchKeys.Builds, P01, TokenLayer.Pipeline);
        TreeNodeViewModel.SetSessionValues(Tag, "39abaa",
            new Dictionary<string, string> { [PatchKeys.Builds] = P01.Replace("20261209.4", "20261210.5") });

        Assert.Equal("OAK_SP2023R2SP2-P01_20261210.5", TreeNodeViewModel.ResolveTokens("[_PatchBuildNumber]", Tag));
    }

    [Fact]
    public void Describe_Should_UseTheSharedPatch_When_SavedToAllPipelines()
    {
        Patching(true);
        TreeNodeViewModel.SetToken(TreeNodeViewModel.SharedScope, PatchKeys.Builds, P01, TokenLayer.GlobalBuild);

        Assert.Equal("OAK_SP2023R2SP2-P01_20261209.4", TreeNodeViewModel.ResolveTokens("[_PatchBuildNumber]", Tag));
    }

    [Fact]
    public void Describe_Should_KeepTheManualValue_When_OneIsSetByHand()
    {
        Patching(true);
        TreeNodeViewModel.SetToken(Tag, PatchKeys.Builds, P01, TokenLayer.Pipeline);
        TreeNodeViewModel.SetToken(Tag, PatchKeys.BuildNumber, "MANUAL_1", TokenLayer.Pipeline);

        Assert.Equal("MANUAL_1", TreeNodeViewModel.ResolveTokens("[_PatchBuildNumber]", Tag));
    }

    [Fact]
    public void Describe_Should_LeaveTheTokenUnresolved_When_ThePipelineDoesNotPatch()
    {
        Patching(false);
        TreeNodeViewModel.SetToken(Tag, PatchKeys.Builds, P01, TokenLayer.Pipeline);

        Assert.False(Assert.Single(TreeNodeViewModel.Describe("[_PatchBuildNumber]", Tag).Tokens).IsResolved);
    }

    // ── run history ─────────────────────────────────────────────────────

    [Fact]
    public void SetBuild_Should_ListThePatchBuildWithTheBaseBeside_When_TheRunPatched()
    {
        var card = new SessionCardVM();

        card.SetBuild("OAK_SP2023R2SP2_20261201.1", "OAK_P01_1, OAK_P02_2");

        Assert.Equal("OAK_P02_2", card.BuildNumber);
        Assert.Equal("OAK_SP2023R2SP2_20261201.1", card.BaseBuildNumber);
    }

    [Fact]
    public void SetBuild_Should_ListTheProductBuildOnly_When_TheRunDidNotPatch()
    {
        var card = new SessionCardVM();

        card.SetBuild("OAK_SP2026_20261130.1", "");

        Assert.Equal("OAK_SP2026_20261130.1", card.BuildNumber);
        Assert.Equal("", card.BaseBuildNumber);
    }

    [Fact]
    public void PatchBuildNumber_Should_BeTheLastPatch_When_TheSessionInstalledTwo()
    {
        Assert.Equal("OAK_P02_2", new ExecutionSession { Patches = "OAK_P01_1, OAK_P02_2" }.PatchBuildNumber);
        Assert.Equal("", new ExecutionSession().PatchBuildNumber);
    }
}
