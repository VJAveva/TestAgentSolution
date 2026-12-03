using System.Text.Json;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Tests.Preflight;

public class PreflightMailTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "preflight-mail-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeFileSystem _fs = new();

    public PreflightMailTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch { /* temp dir */ }
        GC.SuppressFinalize(this);
    }

    private sealed class FakeFileSystem : IPreflightFileSystem
    {
        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string Identity => @"TESTDOMAIN\preflight-test$";
        public PathAccess CheckFile(string path) => Files.Contains(path) ? PathAccess.Exists : PathAccess.Missing;
        public PathAccess CheckDirectory(string path) => PathAccess.Exists;
        public double? FreeSpaceGb(string path) => 500;
    }

    private PreflightReport Run(params IActionNode[] steps)
    {
        var parameters = Path.Combine(_temp, "params.json");
        File.WriteAllText(parameters, JsonSerializer.Serialize(new PipelineParameterConfig
        {
            Global = new(StringComparer.OrdinalIgnoreCase)
            {
                ["_EmailCheck"] = "a@x.com, b@y.com; c@z.com",
                ["_Results"] = @"C:\Results",
            },
        }));
        var config = new WatchListConfig
        {
            WatchItems =
            [
                new WatchItemConfig
                {
                    Tag = "Sanity",
                    Path = @"C:\Triggers",
                    Events =
                    [
                        new EventConfig
                        {
                            Type = "Renamed",
                            Children = [new InitializeConfig { Tag = "Init", ParameterFile = parameters }, .. steps],
                        },
                    ],
                },
            ],
        };
        return new PreflightRunner(_fs, PreflightAgentFacts.Unknown).Run(new PreflightRequest
        {
            Config = config,
            Pipeline = config.WatchItems[0],
            Scope = PreflightScope.Pipeline,
        });
    }

    private static ActionConfig Mail(string to, string attachment = "") => new()
    {
        Tag = "Report", Type = ActionType.SendMail, From = "qa@x.com", To = to, Attachment = attachment,
    };

    private static List<PreflightCheck> MailRows(PreflightReport report)
        => report.Checks.Where(c => c.Name.StartsWith("Mail 'Report'", StringComparison.Ordinal)).ToList();

    [Fact]
    public void Run_Should_PassAndCountRecipients_When_TheTokenHoldsThreeAddresses()
    {
        var row = Assert.Single(MailRows(Run(Mail("[_EmailCheck]"))));

        Assert.Equal(PreflightStatus.Pass, row.Status);
        Assert.Equal("3 recipients.", row.Detail);
    }

    [Fact]
    public void Run_Should_Fail_When_AnAddressIsInvalid()
    {
        var row = Assert.Single(MailRows(Run(Mail("a@x.com; nobody"))));

        Assert.Equal(PreflightStatus.Fail, row.Status);
        Assert.Contains("To 'nobody' is not a valid address", row.Detail);
    }

    [Fact]
    public void Run_Should_FailTheTokenCheck_When_AMailFieldTokenIsUnresolved()
    {
        var report = Run(Mail("[_Nobody]"));

        Assert.False(report.CanRun);
        Assert.Contains(report.Checks, c => c.Name == "Token resolution" && c.Status == PreflightStatus.Fail && c.Detail.Contains("_Nobody"));
    }

    [Fact]
    public void Run_Should_WarnForAMissingAttachment_And_PassAFoundOne()
    {
        _fs.Files.Add(@"C:\Logs\a.log");

        var rows = MailRows(Run(Mail("a@x.com", @"C:\Logs\a.log, C:\Logs\gone.log")));

        Assert.Equal(PreflightStatus.Pass, rows.Single(r => r.Name.Contains("a.log")).Status);
        Assert.Equal(PreflightStatus.Warn, rows.Single(r => r.Name.Contains("gone.log")).Status);
    }

    [Fact]
    public void Run_Should_NotWarn_When_AnEarlierStepWritesTheAttachmentFolder()
    {
        var copy = new ActionConfig { Tag = "Collect", Type = ActionType.RunCommand, Command = "robocopy", Parameters = @"\\drop\x [_Results] /E" };

        var rows = MailRows(Run(copy, Mail("a@x.com", @"C:\Results\report.html")));

        Assert.Equal(PreflightStatus.Info, rows.Single(r => r.Name.Contains("report.html")).Status);
    }
}
