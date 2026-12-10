using System.IO;
using System.Net.Mail;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

/// <summary>SendMail used to log only "Failure sending mail." - the cause lives in the inner exceptions.</summary>
public sealed class SendMailDiagnosticsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sendmail-" + Guid.NewGuid().ToString("N")[..8]);

    public SendMailDiagnosticsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private FileInfo File(string name, int bytes)
    {
        var path = Path.Combine(_dir, name);
        System.IO.File.WriteAllBytes(path, new byte[bytes]);
        return new FileInfo(path);
    }

    [Theory]
    [InlineData(@"a.trx,b.zip", new[] { "a.trx", "b.zip" })]
    [InlineData(@"a.trx; b.zip ;c.log", new[] { "a.trx", "b.zip", "c.log" })]
    [InlineData(@" a.trx ; ; b.zip, ", new[] { "a.trx", "b.zip" })]
    [InlineData("", new string[0])]
    public void SplitPaths_Should_AcceptCommaAndSemicolon_When_TrimmingSpaces(string value, string[] expected)
    {
        Assert.Equal(expected, MailDiagnostics.SplitPaths(value));
    }

    [Fact]
    public async Task SendMail_Should_SendWithAWarningNamingTheMissingOne_When_SemicolonSeparatedAttachmentsAreGiven()
    {
        var present = File("results.trx", 10).FullName;
        var gone = Path.Combine(_dir, "gone.zip");

        var (outcome, eml) = await Send(Mail($"{present} ; {gone}"));

        Assert.Equal(ActionOutcome.Warning, outcome);
        Assert.Contains($"Missing files: {gone}", eml);
        Assert.Contains("results.trx", eml); // the file that exists is still attached
    }

    [Fact]
    public void StampMessageId_Should_SetAUniqueIdOnTheSendersDomain_When_Called()
    {
        using var first = new MailMessage("ci@corp.com", "team@corp.com");
        using var second = new MailMessage("ci@corp.com", "team@corp.com");

        var a = MailDiagnostics.StampMessageId(first);
        var b = MailDiagnostics.StampMessageId(second);

        Assert.Matches(@"^<testcontroller\.\d{14}\.[0-9a-f]{32}@corp\.com>$", a);
        Assert.NotEqual(a, b);
        Assert.Equal(a, first.Headers["Message-ID"]);
    }

    [Fact]
    public void StampedMessageId_Should_GoOutOnTheWire_When_TheMailIsSent()
    {
        var pickup = Directory.CreateDirectory(Path.Combine(_dir, "pickup")).FullName;
        using var message = new MailMessage("ci@corp.com", "team@corp.com") { Subject = "Results", Body = "done" };
        var id = MailDiagnostics.StampMessageId(message);

        using (var client = new SmtpClient("unused") { DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory, PickupDirectoryLocation = pickup })
            client.Send(message);

        var eml = System.IO.File.ReadAllText(Directory.GetFiles(pickup, "*.eml").Single());
        Assert.Contains($"Message-ID: {id}", eml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DescribeSent_Should_NameTheIdServerAndEveryRecipient_When_Sent()
    {
        using var message = new MailMessage("ci@corp.com", "team@corp.com") { Subject = "Results" };
        message.To.Add("lead@corp.com");
        message.CC.Add("qa@corp.com");

        var line = MailDiagnostics.DescribeSent("<id-1@corp.com>", "smtp.corp", 25, message);

        Assert.Equal("Sent <id-1@corp.com> via smtp.corp:25 to team@corp.com, lead@corp.com, qa@corp.com | Subject: Results", line);
    }

    [Fact]
    public void DescribeFailure_Should_ShowTheWholeChainServerAndAttachments_When_TheConnectionFails()
    {
        var ex = new SmtpException("Failure sending mail.",
            new IOException("Unable to connect to the remote server",
                new SocketException((int)SocketError.ConnectionRefused)));

        var msg = MailDiagnostics.DescribeFailure(ex, "smtp.corp", 25, [File("results.trx", 2048), File("log.zip", 1024 * 1024)]);

        Assert.StartsWith("SendMail failed via smtp.corp:25: Failure sending mail. -> Unable to connect to the remote server -> ", msg);
        Assert.Contains("attachments: results.trx, log.zip; 1.0 MB total", msg);
    }

    [Fact]
    public void DescribeFailure_Should_NameTheSmtpStatusAndRecipient_When_RelayIsDenied()
    {
        var ex = new SmtpFailedRecipientException(SmtpStatusCode.MailboxUnavailable, "team@corp.com", "5.7.1 relay denied");

        var msg = MailDiagnostics.DescribeFailure(ex, "smtp.corp", 25, []);

        Assert.Contains("5.7.1 relay denied", msg);
        Assert.Contains("[SMTP status MailboxUnavailable, recipient team@corp.com]", msg);
        Assert.Contains("(no attachments)", msg);
    }

    [Fact]
    public void DescribeFailure_Should_KeepTheSizeLimitText_When_TheMessageIsTooBig()
    {
        var ex = new SmtpException(SmtpStatusCode.ExceededStorageAllocation, "5.3.4 message size exceeds fixed maximum message size");

        var msg = MailDiagnostics.DescribeFailure(ex, "smtp.corp", 587, [File("huge.zip", 30 * 1024 * 1024)]);

        Assert.Contains("message size exceeds", msg);
        Assert.Contains("[SMTP status ExceededStorageAllocation]", msg);
        Assert.Contains("30.0 MB total", msg);
    }

    [Fact]
    public void DescribeFailure_Should_NeverShowACredential_When_TheErrorTextCarriesOne()
    {
        var ex = new SmtpException("Failure sending mail.", new InvalidOperationException("auth failed for user=svc password=hunter2xyz"));

        var msg = MailDiagnostics.DescribeFailure(ex, "smtp.corp", 25, []);

        Assert.DoesNotContain("hunter2xyz", msg);
        Assert.Contains("auth failed", msg);
    }

    [Fact]
    public void MissingFiles_Should_NameEachMissingPathByField_When_SomeDoNotExist()
    {
        var present = File("present.trx", 10).FullName;
        var gone = Path.Combine(_dir, "gone.trx");
        var goneEmbed = Path.Combine(_dir, "summary.html");

        var missing = MailDiagnostics.MissingFiles($"{present}, {gone}", goneEmbed);

        Assert.Equal([$"Attachment file not found: {gone}", $"Embed file not found: {goneEmbed}"], missing);
    }

    private static async Task<(ActionOutcome Outcome, string Error)> Run(string server, int port, ActionConfig mail)
    {
        var cfg = new BuildResultsConfig { SmtpServer = server, SmtpPort = port };
        var sessions = new ExecutionSessionManager();
        var executor = new ActionPipelineExecutor(new Mock<IAgentGrpcDispatcher>().Object, sessions, NullLogger<ActionPipelineExecutor>.Instance,
            new TrxResultsParser(), new BuildResultsAggregator(cfg), new BuildReportHtmlGenerator(cfg), cfg);
        var error = "";
        executor.NodeFailed += (_, _, message, _) => error = message; // what the tree and the log show

        await executor.ExecuteSingleActionTrackedAsync("P", mail, new PipelineExecutionContext(), CancellationToken.None);
        return (sessions.GetHistory(1).Single().ActionResults.Single().Outcome, error);
    }

    private static ActionConfig Mail(string? attachment = null, string? embed = null) => new()
    {
        Tag = "Send results", Type = ActionType.SendMail, From = "ci@corp.com", To = "team@corp.com",
        Title = "Results", Body = "done", Attachment = attachment ?? "", Embed = embed ?? "",
    };

    /// <summary>Runs the step against a pickup folder: the outcome and the mail exactly as it went out.</summary>
    private async Task<(ActionOutcome Outcome, string Eml)> Send(ActionConfig mail)
    {
        var pickup = Directory.CreateDirectory(Path.Combine(_dir, "pickup-" + Guid.NewGuid().ToString("N")[..6])).FullName;
        var cfg = new BuildResultsConfig { SmtpServer = "unused", SmtpPort = 25 };
        var sessions = new ExecutionSessionManager();
        var executor = new ActionPipelineExecutor(new Mock<IAgentGrpcDispatcher>().Object, sessions, NullLogger<ActionPipelineExecutor>.Instance,
            new TrxResultsParser(), new BuildResultsAggregator(cfg), new BuildReportHtmlGenerator(cfg), cfg)
        {
            CreateSmtpClient = () => new SmtpClient("unused")
            {
                DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory, PickupDirectoryLocation = pickup,
            },
        };

        await executor.ExecuteSingleActionTrackedAsync("P", mail, new PipelineExecutionContext(), CancellationToken.None);
        var eml = Directory.GetFiles(pickup, "*.eml").SingleOrDefault() is { } f ? DecodedEml(f) : "";
        return (sessions.GetHistory(1).Single().ActionResults.Single().Outcome, eml);
    }

    /// <summary>The .eml with any base64 / quoted-printable body parts decoded, so assertions read plain text.</summary>
    private static string DecodedEml(string path)
    {
        var raw = System.IO.File.ReadAllText(path);
        var decoded = new System.Text.StringBuilder(raw);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(raw,
                     @"Content-Transfer-Encoding: base64\r\n(?:[^\r\n]+\r\n)*\r\n(?<b>(?:[A-Za-z0-9+/=]+\r\n)+)"))
        {
            try { decoded.AppendLine(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups["b"].Value.Replace("\r\n", "")))); }
            catch (FormatException) { }
        }
        return System.Text.RegularExpressions.Regex.Replace(decoded.ToString(), "=\r\n", "");
    }

    [Fact]
    public async Task SendMail_Should_SendWithAWarning_When_AnAttachmentIsMissing()
    {
        var gone = Path.Combine(_dir, "gone.trx");

        var (outcome, eml) = await Send(Mail(gone));

        Assert.Equal(ActionOutcome.Warning, outcome);
        Assert.Contains("done", eml);
        Assert.Contains($"Missing files: {gone}", eml);
    }

    [Fact]
    public async Task SendMail_Should_SendTheBody_When_TheEmbedFileIsMissing()
    {
        var gone = Path.Combine(_dir, "email.html");

        var (outcome, eml) = await Send(Mail(embed: gone));

        Assert.Equal(ActionOutcome.Warning, outcome);
        Assert.Contains("done", eml);
        Assert.Contains($"Missing files: {gone}", eml);
        Assert.DoesNotContain("File to be embedded not found", eml);
    }

    [Fact]
    public async Task SendMail_Should_Succeed_When_EveryFileExists()
    {
        var trx = File("results.trx", 10).FullName;

        var (outcome, eml) = await Send(Mail(trx));

        Assert.Equal(ActionOutcome.Success, outcome);
        Assert.DoesNotContain("Missing files", eml);
    }

    [Fact]
    public async Task SendMail_Should_ReportWarningToTheTree_When_AFileIsMissing()
    {
        var cfg = new BuildResultsConfig { SmtpServer = "unused", SmtpPort = 25 };
        var pickup = Directory.CreateDirectory(Path.Combine(_dir, "pickup-tree")).FullName;
        var executor = new ActionPipelineExecutor(new Mock<IAgentGrpcDispatcher>().Object, new ExecutionSessionManager(),
            NullLogger<ActionPipelineExecutor>.Instance, new TrxResultsParser(), new BuildResultsAggregator(cfg), new BuildReportHtmlGenerator(cfg), cfg)
        {
            CreateSmtpClient = () => new SmtpClient("unused")
            {
                DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory, PickupDirectoryLocation = pickup,
            },
        };
        var statuses = new List<string>();
        executor.NodeProgress += (node, status, _) => { if (node is ActionConfig) statuses.Add(status); };

        var group = new ActionGroupConfig { Tag = "Mail", Children = [Mail(Path.Combine(_dir, "gone.trx"))] };
        await executor.ExecuteGroupTrackedAsync("P", group, new PipelineExecutionContext(), CancellationToken.None);

        Assert.Equal(["Running", "Warning"], statuses);
    }

    [Fact]
    public async Task SendMail_Should_ReportTheInnerCause_When_TheServerRefusesTheConnection()
    {
        var trx = File("results.trx", 2048).FullName;

        var (outcome, error) = await Run("127.0.0.1", 1, Mail(trx)); // nothing listens on port 1

        Assert.Equal(ActionOutcome.Failed, outcome);
        Assert.StartsWith("SendMail failed via 127.0.0.1:1: Failure sending mail. -> ", error);
        Assert.Contains("attachments: results.trx; 2 KB total", error);
    }
}
