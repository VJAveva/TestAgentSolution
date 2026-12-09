using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels;
using TestControllerGrpc.ViewModels.Execution;

namespace TestControllerGrpc.Tests.ViewModels;

/// <summary>The tree previews [_PatchBuildNumber] from _PatchBuilds, so Save Patch needs nothing extra.</summary>
[Collection("TokenState")]
public sealed class PatchBuildNumberTreeTests : IDisposable
{
    private const string Tag = "SP2023R2SP2P01-Five Nodes";
    private const string P01 = @"\\DevTFSBldoaksp\REPL\Ado\SP-Patch\OAK_SP2023R2SP2-P01_20261209.4";

    public PatchBuildNumberTreeTests() => TreeNodeViewModel.ClearTokenScopes();

    public void Dispose() => TreeNodeViewModel.ClearTokenScopes();

    private static WatchItemConfig Pipeline(bool patchEnabled) => new() { Tag = Tag, Path = @"C:\Drops\x", PatchEnabled = patchEnabled };

    [Fact]
    public void AddDerivedPatchBuildNumber_Should_ShowThePatchFolder_When_ThePipelineHasAPatch()
    {
        TreeNodeViewModel.SetToken(Tag, PatchKeys.Builds, P01, TokenLayer.Pipeline);

        MainViewModel.AddDerivedPatchBuildNumber(Pipeline(true));

        Assert.Equal("OAK_SP2023R2SP2-P01_20261209.4", TreeNodeViewModel.ResolveTokens("[_PatchBuildNumber]", Tag));
    }

    [Fact]
    public void AddDerivedPatchBuildNumber_Should_UseTheSharedPatch_When_SavedToAllPipelines()
    {
        TreeNodeViewModel.SetToken(TreeNodeViewModel.SharedScope, PatchKeys.Builds, P01, TokenLayer.GlobalBuild);

        MainViewModel.AddDerivedPatchBuildNumber(Pipeline(true));

        Assert.Equal("OAK_SP2023R2SP2-P01_20261209.4", TreeNodeViewModel.ResolveTokens("[_PatchBuildNumber]", Tag));
    }

    [Fact]
    public void AddDerivedPatchBuildNumber_Should_KeepTheManualValue_When_OneIsSetByHand()
    {
        TreeNodeViewModel.SetToken(Tag, PatchKeys.Builds, P01, TokenLayer.Pipeline);
        TreeNodeViewModel.SetToken(Tag, PatchKeys.BuildNumber, "MANUAL_1", TokenLayer.Pipeline);

        MainViewModel.AddDerivedPatchBuildNumber(Pipeline(true));

        Assert.Equal("MANUAL_1", TreeNodeViewModel.ResolveTokens("[_PatchBuildNumber]", Tag));
    }

    [Fact]
    public void AddDerivedPatchBuildNumber_Should_AddNothing_When_ThePipelineDoesNotPatch()
    {
        TreeNodeViewModel.SetToken(Tag, PatchKeys.Builds, P01, TokenLayer.Pipeline);

        MainViewModel.AddDerivedPatchBuildNumber(Pipeline(false));

        Assert.False(TreeNodeViewModel.TokensFor(Tag).ContainsKey(PatchKeys.BuildNumber));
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
