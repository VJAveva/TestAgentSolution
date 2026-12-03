using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

public class MailListsTests
{
    [Theory]
    [InlineData("a@x.com, b@y.com, c@z.com")]
    [InlineData("a@x.com; b@y.com; c@z.com")]
    [InlineData("a@x.com, b@y.com;c@z.com ;")]
    public void Recipients_Should_ReturnThreeValidEntries_When_SeparatedByCommaOrSemicolon(string to)
    {
        var recipients = MailLists.Recipients(to);

        Assert.Equal(["a@x.com", "b@y.com", "c@z.com"], recipients.Select(r => r.Text));
        Assert.All(recipients, r => Assert.True(r.IsValid));
    }

    [Fact]
    public void CreateMessage_Should_AddEveryRecipient_When_ToAndCcHoldSeveral()
    {
        var (message, problem) = MailLists.CreateMessage(new ActionConfig
        {
            From = "qa@x.com", To = "a@x.com, b@y.com; c@z.com", Cc = "d@x.com;e@x.com", Title = "Run",
        });

        using (message)
        {
            Assert.Null(problem);
            Assert.Equal(3, message!.To.Count);
            Assert.Equal(2, message.CC.Count);
            Assert.Equal("Run", message.Subject);
        }
    }

    [Theory]
    [InlineData("a@x.com, not-an-address", "To 'not-an-address' (not a valid address)")]
    [InlineData("a@x.com, [_EmailCheck]", "To '[_EmailCheck]' ([_EmailCheck] not set)")]
    public void CreateMessage_Should_NotSend_When_AnyRecipientIsBad(string to, string expected)
    {
        var (message, problem) = MailLists.CreateMessage(new ActionConfig { From = "qa@x.com", To = to });

        Assert.Null(message);
        Assert.Contains(expected, problem);
    }

    [Fact]
    public void CreateMessage_Should_NotSend_When_ToIsEmpty()
    {
        var (message, problem) = MailLists.CreateMessage(new ActionConfig { From = "qa@x.com", To = " ; " });

        Assert.Null(message);
        Assert.Equal("SendMail: To is required.", problem);
    }

    [Fact]
    public void Recipients_Should_SayNotSet_When_AnEntryStillHoldsAToken()
    {
        var r = Assert.Single(MailLists.Recipients("[_EmailCheck]"));

        Assert.False(r.IsValid);
        Assert.Equal("[_EmailCheck] not set", r.Problem);
    }

    [Fact]
    public void InspectFiles_Should_ReportFoundNotFoundAndWillBeCreated_When_GivenSeveralPaths()
    {
        var produced = MailLists.ProducedFolders([@"robocopy \\drop\x C:\Results /E", null]);

        var files = MailLists.InspectFiles(@"C:\Logs\a.log; C:\Logs\gone.log, C:\Results\report.html",
            path => path == @"C:\Logs\a.log" ? new MailFileProbe(true, 2048) : new MailFileProbe(false, null),
            produced);

        Assert.Equal([MailFileState.Found, MailFileState.NotFound, MailFileState.WillBeCreated], files.Select(f => f.State));
        Assert.Equal(2048, MailLists.TotalBytes(files));
    }

    [Fact]
    public void InspectFiles_Should_MarkTheEntryUnresolved_When_ItHoldsAToken()
    {
        var file = Assert.Single(MailLists.InspectFiles("[_Report]", _ => throw new InvalidOperationException("no probe"), []));

        Assert.Equal(MailFileState.Unresolved, file.State);
    }

    [Theory]
    [InlineData(12, "12 B")]
    [InlineData(2048, "2 KB")]
    [InlineData(11 * 1024 * 1024, "11.0 MB")]
    public void Size_Should_PickTheUnit_When_Formatting(long bytes, string expected)
        => Assert.Equal(expected, MailLists.Size(bytes));

    [Fact]
    public void CountText_Should_SayRecipients_When_Counting()
    {
        Assert.Equal("To: 3 recipients", MailLists.CountText("To", 3));
        Assert.Equal("Cc: 1 recipient", MailLists.CountText("Cc", 1));
    }
}
