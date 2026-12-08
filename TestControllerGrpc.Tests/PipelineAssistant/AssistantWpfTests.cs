using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TestController.Persistence.PipelineAssistant;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Configuration;
using TestControllerGrpc.Core.PipelineAssistant;
using TestControllerGrpc.Identity;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.Tests.Ui;
using TestControllerGrpc.ViewModels;
using TestControllerGrpc.ViewModels.PipelineAssistant;
using TestControllerGrpc.Views.Dialogs;

namespace TestControllerGrpc.Tests.PipelineAssistant;

/// <summary>The WPF seams of the assistant: the unsaved-edits guard, the re-check after reload, and both windows loading.</summary>
public sealed class AssistantWpfTests : IDisposable
{
    private const string Request = "SP2023R2SP2 three nodes with patch";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pa-wpf-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _watchList;

    public AssistantWpfTests()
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

    private PipelineAssistantService Service(ILearnStore? store = null)
    {
        var library = new WatchListConfig
        {
            Templates = new[] { "Fleet10-WatchList.xml", "SPTest-WatchList.xml" }
                .SelectMany(f => WatchListXmlParser.Load(Path.Combine(Repo.GoldenFolder, "reference", f)).Templates).ToList(),
        };
        return new PipelineAssistantService(KbLoader.Load(Repo.KbFolder), () => library, _watchList,
            Path.Combine(_root, "Parameters"), store, new AllowAll(), new NoAudit());
    }

    private static MainViewModel BareMainViewModel() => (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));

    // ── unsaved-edits guard ─────────────────────────────────────────────

    [Fact]
    public async Task AttachAssistant_Should_RefuseApplyWhileTheTreeIsDirty_And_AllowItOnceSaved()
    {
        var service = Service();
        var main = BareMainViewModel();
        main.AttachAssistant(service);
        var (id, _) = service.Propose(Request, null);
        var before = File.ReadAllText(_watchList);

        main.IsDirty = true;
        var refused = await service.ApplyAsync(id!, DefaultUser.ForClient(ClientKind.Wpf));
        Assert.Equal(AssistantActionStatus.Busy, refused.Status);
        Assert.Equal(before, File.ReadAllText(_watchList));

        main.IsDirty = false;
        var applied = await service.ApplyAsync(id!, DefaultUser.ForClient(ClientKind.Wpf));
        Assert.Equal(AssistantActionStatus.Applied, applied.Status);
    }

    [Fact]
    public void Constructor_Should_AttachTheAssistant_When_OneIsRegistered()
    {
        var source = File.ReadAllText(Path.Combine(Repo.Root, "TestControllerGrpc", "ViewModels", "MainViewModel.cs"));

        Assert.Contains("if (pipelineAssistant is not null) AttachAssistant(pipelineAssistant);", source);
    }

    // ── re-check after the reload ───────────────────────────────────────

    [Fact]
    public void TakeRevalidationRequest_Should_ReturnTheReasonOnce_When_TheAssistantWrote()
    {
        var main = BareMainViewModel();
        Assert.Null(main.TakeRevalidationRequest());

        main.RevalidateAfterNextReload("Pipeline Assistant apply");

        Assert.Equal("Pipeline Assistant apply", main.TakeRevalidationRequest());
        Assert.Null(main.TakeRevalidationRequest());
    }

    [Fact]
    public void OnConfigReloaded_Should_RunTheRequestedRecheck_When_EitherReloadPathFinishes()
    {
        var source = File.ReadAllText(Path.Combine(Repo.Root, "TestControllerGrpc", "ViewModels", "MainViewModel.Helpers.cs"));
        var start = source.IndexOf("private void OnConfigReloaded(", StringComparison.Ordinal);
        var end = source.IndexOf("private void OnLogEntry(", start, StringComparison.Ordinal);
        var body = source[start..end];

        // after both branches, not inside one, so a differential reload is re-checked too
        var elseBranch = body.LastIndexOf("ApplyConfig(config);", StringComparison.Ordinal);
        Assert.True(elseBranch > 0);
        Assert.Matches(@"ApplyConfig\(config\);\s*\}\s*RevalidateIfRequested\(\);", body[elseBranch..]);
    }

    // ── windows load ────────────────────────────────────────────────────

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Find<T>(child)) yield return nested;
        }
    }

    private static CurrentUserHolder Admin()
    {
        var options = new Options<RbacOptions>(new RbacOptions { Enabled = true });
        var holder = new CurrentUserHolder(options);
        holder.SetUser(new AuthUserInfo(Guid.NewGuid().ToString("D"), "u", "U", nameof(Role.Administrator), ClientKind.Wpf.ToString(),
            PermissionCatalog.GetPermissionsForRole(nameof(Role.Administrator)).Select(p => p.ToString()).ToList(), false, false, []));
        return holder;
    }

    [Fact]
    public void AssistantWindow_Should_LoadAndShowTheProposalCard_When_ARequestIsProposed()
    {
        var service = Service();
        var texts = WpfTestHost.Run(() =>
        {
            var holder = Admin();
            var vm = new PipelineAssistantViewModel(service, new CapabilityChecker(holder, new Options<RbacOptions>(new() { Enabled = true })), holder)
            {
                RequestText = Request,
            };
            var window = new PipelineAssistantWindow(vm) { ShowActivated = false, Left = -10000, Top = -10000 };
            window.Show();
            try
            {
                vm.DescribeCommand.Execute(null);
                window.UpdateLayout();
                return Find<TextBlock>(window).Select(t => t.Text).ToList();
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Contains("SP2023R2SP2P01-Three Nodes", texts);
        Assert.Contains(texts, t => t.Contains("proposed", StringComparison.Ordinal));
    }

    [Fact]
    public void AdminWindow_Should_LoadAndListTheLearnedWords_When_Opened()
    {
        var store = new SqliteLearnStore(Path.Combine(_root, "learn.db"));
        for (var i = 0; i < 3; i++) store.ObserveSynonym("big box", "pool", "Sanity");
        var service = Service(store);

        var (rows, title) = WpfTestHost.Run(() =>
        {
            var window = new PipelineAssistantAdminWindow(new PipelineAssistantAdminViewModel(service, Admin()))
            {
                ShowActivated = false, Left = -10000, Top = -10000,
            };
            window.Show();
            try
            {
                window.UpdateLayout();
                return (Find<ListView>(window).Single().Items.Count, window.Title);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(1, rows);
        Assert.Equal("Pipeline Assistant", title);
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

    private sealed class Options<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
