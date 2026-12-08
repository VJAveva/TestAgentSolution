using TestControllerGrpc.Authorization;
using TestControllerGrpc.Configuration;
using TestControllerGrpc.Core.PipelineAssistant;
using TestControllerGrpc.Identity;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels.PipelineAssistant;

namespace TestControllerGrpc.Tests.PipelineAssistant;

/// <summary>The WPF "Describe a pipeline" window's flow over the real engine and the golden fixtures.</summary>
public sealed class PipelineAssistantViewModelTests : IDisposable
{
    private const string PatchRequest = "SP2023R2SP2 three nodes with patch";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pa-vm-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _watchList;
    private readonly List<string> _beforeWrites = [];

    public PipelineAssistantViewModelTests()
    {
        var source = Path.Combine(Repo.GoldenFolder, "fixtures", "Parameters");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(_root, "Parameters", Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        _watchList = Path.Combine(_root, "WatchList.xml");
        File.WriteAllText(_watchList, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<WatchList>\n</WatchList>\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private PipelineAssistantViewModel Vm(string role = nameof(Role.Administrator))
    {
        var library = new WatchListConfig
        {
            Templates = new[] { "Fleet10-WatchList.xml", "SPTest-WatchList.xml" }
                .SelectMany(f => WatchListXmlParser.Load(Path.Combine(Repo.GoldenFolder, "reference", f)).Templates).ToList(),
        };
        var service = new PipelineAssistantService(KbLoader.Load(Repo.KbFolder), () => library, _watchList,
            Path.Combine(_root, "Parameters"), null, new AllowAll(), new NoAudit());

        var options = new TestOptionsMonitor<RbacOptions>(new RbacOptions { Enabled = true });
        var holder = new CurrentUserHolder(options);
        holder.SetUser(new AuthUserInfo(
            UserId: Guid.NewGuid().ToString("D"), Username: "u", DisplayName: "U", Role: role, ClientKind: ClientKind.Wpf.ToString(),
            Capabilities: PermissionCatalog.GetPermissionsForRole(role).Select(p => p.ToString()).ToList(),
            MustChangePassword: false, IsGuest: false, AssignedPipelineIds: []));
        return new PipelineAssistantViewModel(service, new CapabilityChecker(holder, options), holder, _beforeWrites.Add);
    }

    [Fact]
    public void Describe_Should_AskWithChips_When_TheRequestNamesNoRelease()
    {
        var vm = Vm();
        vm.RequestText = "five nodes";

        vm.DescribeCommand.Execute(null);

        Assert.True(vm.HasQuestions);
        Assert.Contains(vm.Questions.SelectMany(q => q.Chips), c => c.QuestionId == "release" && c.Label == "SP2026");
        Assert.False(vm.HasProposal);
        Assert.False(vm.AcceptCommand.CanExecute(null));
    }

    [Fact]
    public void Answer_Should_ProposeThePipeline_When_ThePoolChipIsClicked()
    {
        var vm = Vm();
        vm.RequestText = "SP2026";
        vm.DescribeCommand.Execute(null);
        var chip = vm.Questions.SelectMany(q => q.Chips).Single(c => c.QuestionId == "pool" && c.Label == "Sanity (5 nodes)");

        vm.AnswerCommand.Execute(chip);

        Assert.False(vm.HasQuestions);
        Assert.Equal("SP2026-Five Nodes", Assert.Single(vm.Pipelines).Tag);
        Assert.True(vm.HasProposal);
    }

    [Fact]
    public async Task AcceptThenUndo_Should_AddAndRemoveThePipeline_When_TheProposalIsClean()
    {
        var vm = Vm();
        var before = File.ReadAllText(_watchList);
        vm.RequestText = PatchRequest;
        vm.DescribeCommand.Execute(null);
        Assert.True(vm.AcceptCommand.CanExecute(null));

        await vm.AcceptCommand.ExecuteAsync(null);

        Assert.Contains("SP2023R2SP2P01-Three Nodes", File.ReadAllText(_watchList));
        Assert.False(vm.HasProposal);
        Assert.True(vm.UndoCommand.CanExecute(null));

        await vm.UndoCommand.ExecuteAsync(null);

        Assert.Equal(before, File.ReadAllText(_watchList));
        Assert.Equal(["Pipeline Assistant apply", "Pipeline Assistant undo"], _beforeWrites);
        Assert.False(vm.UndoCommand.CanExecute(null));
    }

    [Fact]
    public void Accept_Should_BeDisabledAndShowTheFix_When_AProblemIsAFail()
    {
        var vm = Vm();
        vm.RequestText = "SP2026R2 five nodes with patch";

        vm.DescribeCommand.Execute(null);

        var fail = Assert.Single(vm.Problems, p => p.IsFail);
        Assert.Equal("RELEASE_PATCH_SUPPORTED", fail.Rule);
        Assert.False(string.IsNullOrEmpty(fail.Fix));
        Assert.False(vm.AcceptCommand.CanExecute(null));
    }

    [Fact]
    public void Accept_Should_BeDisabled_When_TheUserIsNotAnAdministrator()
    {
        var vm = Vm(nameof(Role.Engineer));
        vm.RequestText = PatchRequest;

        vm.DescribeCommand.Execute(null);

        Assert.True(vm.HasProposal);
        Assert.False(vm.AcceptCommand.CanExecute(null));
    }

    [Fact]
    public void Edit_Should_DropTheProposalAndKeepTheText_When_Clicked()
    {
        var vm = Vm();
        vm.RequestText = PatchRequest;
        vm.DescribeCommand.Execute(null);

        vm.EditCommand.Execute(null);

        Assert.False(vm.HasProposal);
        Assert.Empty(vm.Pipelines);
        Assert.Equal(PatchRequest, vm.RequestText);
    }

    private sealed class AllowAll : IAuthorizationService
    {
        public Task<AuthDecision> CanAsync(IUserContext user, Permission permission, string? resourceId = null, CancellationToken ct = default)
            => Task.FromResult(AuthDecision.Allow("test"));
    }

    private sealed class NoAudit : IAuditWriter
    {
        public void Enqueue(AuditEntry entry) { }
    }

    private sealed class TestOptionsMonitor<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
