using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels;
using TestControllerGrpc.Views.Dialogs;

namespace TestControllerGrpc.Tests.Ui;

/// <summary>Validate All, WPF side: the results window, the tree badge and the way back to the tree.</summary>
public sealed class ValidateAllWindowTests
{
    private const string WatchList =
        "<WatchList>\n" +
        "  <Templates>\n" +
        "    <Template ID=\"Prep\">\n" +
        "      <Action Tag=\"Clean\" Type=\"RunCommand\" Command=\"clean.bat\" />\n" +
        "    </Template>\n" +
        "  </Templates>\n" +
        "  <WatchItem Tag=\"Blocked\" Path=\"C:\\drop\\\" Filter=\"a.txt\">\n" +
        "    <Event Type=\"Renamed\" ExecutionType=\"Sequential\">\n" +
        "      <Ref TemplateID=\"Prep\" />\n" +
        "      <ActionGroup Tag=\"Install\" ExecutionType=\"Sequential\">\n" +
        "        <Action Tag=\"Setup\" Type=\"RunCommand\" Command=\"setup.exe\" />\n" +
        "      </ActionGroup>\n" +
        "    </Event>\n" +
        "  </WatchItem>\n" +
        "  <WatchItem Tag=\"Warned\" Path=\"C:\\drop\\\" Filter=\"b.txt\" />\n" +
        "  <WatchItem Tag=\"Ready\" Path=\"C:\\drop\\\" Filter=\"c.txt\" />\n" +
        "</WatchList>";

    private static ValidateAllResult Result()
    {
        var result = new ValidateAllResult { Mode = ValidationMode.Quick, Elapsed = TimeSpan.FromMilliseconds(120) };

        var blocked = new PipelineValidation { Tag = "Blocked", ParameterSource = "p.json/Main" };
        blocked.Problems.Add(new(PreflightStatus.Fail, "[_SetupFolder]: not set - used by 'Setup'", ["Setup"], "Add it to p.json"));
        blocked.Problems.Add(new(PreflightStatus.Warn, "Missing Ref", ["WatchItem[Blocked].Event[Renamed].Group[Install]"]));
        blocked.Tokens.Add(new("_Password", SecurityRedactor.Redacted, "Profile", ["Setup"]));

        var warned = new PipelineValidation { Tag = "Warned", ParameterSource = "(none)" };
        warned.Problems.Add(new(PreflightStatus.Warn, "Trigger key BuildNumber is not set", []));

        var ready = new PipelineValidation { Tag = "Ready", ParameterSource = "(none)" };
        ready.Problems.Add(new(PreflightStatus.Info, "Pipeline name does not follow <Release>[Pnn]-<description>", []));

        result.Pipelines.AddRange([blocked, warned, ready]);
        return result;
    }

    private static TreeNodeViewModel Tree() =>
        TreeNodeViewModel.FromWatchList(WatchListXmlParser.DeserializeWatchList(WatchList)!);

    private static TreeNodeViewModel Pipeline(TreeNodeViewModel root, string tag) =>
        MainViewModel.FindWatchItemNode(root, tag)!;

    // ── Window ───────────────────────────────────────────────────────

    [Fact]
    public void Window_Should_OpenAndListEveryPipeline_When_ShownWithAResult()
    {
        var (rows, title) = WpfTestHost.Run(() =>
        {
            var vm = new ValidateAllViewModel(Result(), _ => Task.FromResult(Result()));
            var window = new ValidateAllWindow(vm) { ShowActivated = false, Left = -10000, Top = -10000 };
            window.Show();
            try
            {
                window.UpdateLayout();
                var grid = (DataGrid)window.FindName("PipelineGrid");
                return (grid.Items.Count, window.Title);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(3, rows);
        Assert.Equal("Validate All Pipelines", title);
    }

    [Theory]
    [InlineData("All", 3)]
    [InlineData("Fail", 1)]
    [InlineData("Warn", 1)]
    [InlineData("OK", 1)]
    public void Filter_Should_ShowOnlyMatchingRows_When_ChipSelected(string filter, int expected)
    {
        var count = WpfTestHost.Run(() =>
        {
            var vm = new ValidateAllViewModel(Result(), _ => Task.FromResult(Result())) { Filter = filter };
            return vm.RowsView.Cast<object>().Count();
        });

        Assert.Equal(expected, count);
    }

    [Fact]
    public void ReportText_Should_NotContainASecret_When_CopiedOrSaved()
    {
        var vm = WpfTestHost.Run(() => new ValidateAllViewModel(Result(), _ => Task.FromResult(Result())));

        Assert.Contains("Blocked", vm.ReportText);
        var markdown = vm.ToMarkdown();
        Assert.Contains("| FAIL | Blocked | p.json/Main |", markdown);
        Assert.Contains("| [_Password] | " + SecurityRedactor.Redacted + " | Profile | Setup |", markdown);
    }

    // ── Tree badge ───────────────────────────────────────────────────

    [Fact]
    public void Badges_Should_FollowTheResult_When_Applied()
    {
        var root = WpfTestHost.Run(Tree);

        MainViewModel.ApplyValidationBadges(root, Result());

        Assert.Equal("Fail", Pipeline(root, "Blocked").ValidationStatus);
        Assert.Contains("[_SetupFolder]: not set", Pipeline(root, "Blocked").ValidationTooltip);
        Assert.Contains("Missing Ref", Pipeline(root, "Blocked").ValidationTooltip);
        Assert.Equal("Warn", Pipeline(root, "Warned").ValidationStatus);
        Assert.Equal("", Pipeline(root, "Ready").ValidationStatus); // Info alone is not a badge
        Assert.Equal("", Pipeline(root, "Ready").ValidationTooltip);
    }

    [Fact]
    public void Badges_Should_Clear_When_ResultIsNullOrPipelineNowOk()
    {
        var root = WpfTestHost.Run(Tree);
        MainViewModel.ApplyValidationBadges(root, Result());

        var fixedRun = Result();
        fixedRun.Pipelines.RemoveAll(p => p.Tag == "Blocked");
        MainViewModel.ApplyValidationBadges(root, fixedRun);
        Assert.Equal("", Pipeline(root, "Blocked").ValidationStatus);
        Assert.Equal("Warn", Pipeline(root, "Warned").ValidationStatus);

        MainViewModel.ApplyValidationBadges(root, null);
        Assert.Equal("", Pipeline(root, "Warned").ValidationStatus);
    }

    [Theory]
    [InlineData("Fail", "FAIL")]
    [InlineData("Warn", "WARN")]
    [InlineData("", null)]
    public void BadgeTemplate_Should_ShowTheStatus_When_ValidationStatusIsSet(string status, string? expectedText)
    {
        var text = WpfTestHost.Run(() =>
        {
            var node = new TreeNodeViewModel { NodeKind = NodeKinds.WatchItem, DisplayText = "P", ValidationStatus = status };
            var presenter = new ContentPresenter
            {
                Content = node,
                ContentTemplate = (DataTemplate)Application.Current.Resources["WatchTreeSpecTemplate"],
            };
            presenter.Measure(new Size(800, 100));
            presenter.Arrange(new Rect(0, 0, 800, 100));
            presenter.UpdateLayout();

            var badge = Find<Border>(presenter, b => Grid.GetColumn(b) == 8);
            Assert.NotNull(badge);
            return badge!.Visibility == Visibility.Visible ? ((TextBlock)badge.Child).Text : null;
        });

        Assert.Equal(expectedText, text);
    }

    // ── Navigation ───────────────────────────────────────────────────

    [Fact]
    public void DoubleClickedProblem_Should_RequestItsPipelineAndStep_When_Navigated()
    {
        (string Tag, string? Step)? requested = null;
        var vm = WpfTestHost.Run(() => new ValidateAllViewModel(Result(), _ => Task.FromResult(Result())));
        vm.NavigateRequested += (tag, step) => requested = (tag, step);

        vm.Navigate(vm.Rows[0].Problems[0]);

        Assert.Equal(("Blocked", "Setup"), requested);
    }

    [Theory]
    [InlineData("Setup", "Setup")]
    [InlineData("WatchItem[Blocked].Event[Renamed].Group[Install]", "Install")]
    [InlineData("WatchItem[Blocked].Event[Renamed].Group[Install].Action[Setup]", "Setup")]
    [InlineData("WatchItem[Blocked]/ActionGroup[Install]/Action[Setup]", "Setup")]
    [InlineData("WatchItem[Blocked].Event[Renamed]", null)]
    [InlineData("", null)]
    public void StepTarget_Should_NameTheDeepestStep_When_GivenAStepOrNodePath(string step, string? expected)
    {
        Assert.Equal(expected, ValidateAllViewModel.StepTarget(step));
    }

    [Theory]
    [InlineData("Setup", NodeKinds.Action)]
    [InlineData("Install", NodeKinds.ActionGroup)]
    [InlineData("Prep", NodeKinds.Ref)]
    [InlineData("Clean", NodeKinds.Action)] // inside the Ref expansion
    public void FindStepNode_Should_SelectTheNamedStep_When_ItIsInThePipeline(string name, string kind)
    {
        var root = WpfTestHost.Run(Tree);

        var node = MainViewModel.FindStepNode(Pipeline(root, "Blocked"), name);

        Assert.NotNull(node);
        Assert.Equal(kind, node!.NodeKind);
    }

    [Fact]
    public void FindStepNode_Should_ReturnNull_When_StepIsInAnotherPipeline()
    {
        var root = WpfTestHost.Run(Tree);

        Assert.Null(MainViewModel.FindStepNode(Pipeline(root, "Warned"), "Setup"));
    }

    private static T? Find<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
    {
        if (root is T t && match(t)) return t;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = Find(VisualTreeHelper.GetChild(root, i), match);
            if (found is not null) return found;
        }
        return null;
    }
}
