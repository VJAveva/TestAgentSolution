using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels;

namespace TestControllerGrpc.Tests.ViewModels;

/// <summary>The shared Node Properties field: resolved line, recipient chips and attachment states.</summary>
[Collection("TokenState")]
public class TokenFieldTests : IDisposable
{
    private readonly Func<string, MailFileProbe> _realProbe = TokenFieldVM.Probe;

    public TokenFieldTests()
    {
        TreeNodeViewModel.ClearTokenScopes();
        TreeNodeViewModel.ClearSessionValues();
        TemplateRunContext.ClearAll();
    }

    public void Dispose()
    {
        TokenFieldVM.Probe = _realProbe;
        TreeNodeViewModel.ClearTokenScopes();
        TreeNodeViewModel.ClearSessionValues();
        TemplateRunContext.ClearAll();
        GC.SuppressFinalize(this);
    }

    private static TreeNodeViewModel Mail(ActionConfig action)
    {
        action.Type = ActionType.SendMail;
        var config = new WatchListConfig
        {
            WatchItems =
            [
                new WatchItemConfig
                {
                    Tag = "Sanity",
                    Path = @"C:\Triggers",
                    Events = [new EventConfig { Type = "Renamed", Children = [action] }],
                },
            ],
        };
        return TreeNodeViewModel.FromWatchList(config).Children.Single(c => c.Tag == "Sanity").Children[0].Children[0];
    }

    [Theory]
    [InlineData("a@x.com, b@y.com; c@z.com")]
    [InlineData("a@x.com;b@y.com;c@z.com")]
    public void ToField_Should_ShowThreeChips_When_TheTokenValueHoldsThreeAddresses(string value)
    {
        TreeNodeViewModel.SetToken("Sanity", "_EmailCheck", value, TokenLayer.Pipeline);

        var field = Mail(new ActionConfig { To = "[_EmailCheck]" }).ToField;

        Assert.Equal(3, field.Recipients.Count);
        Assert.All(field.Recipients, r => Assert.True(r.IsValid));
        Assert.Equal("To: 3 recipients", field.CountText);
        Assert.Equal("Ok", field.Status);
        Assert.Equal("[_EmailCheck] = " + value + " - from Pipeline", field.Segments.Single().Tooltip);
    }

    [Fact]
    public void ToField_Should_FlagTheChip_When_AnAddressIsInvalid()
    {
        var field = Mail(new ActionConfig { To = "a@x.com, nobody" }).ToField;

        Assert.False(field.Recipients[1].IsValid);
        Assert.Equal("Error", field.Status);
        Assert.Contains("'nobody' is not a valid address", field.StatusText);
    }

    [Fact]
    public void Field_Should_ShowNotSet_When_TheTokenIsUnresolved()
    {
        var field = Mail(new ActionConfig { Title = "Run [_BuildNumber]" }).TitleField;

        Assert.Equal("Run [_BuildNumber] not set", field.ResolvedText);
        Assert.True(field.Segments[1].IsUnresolved);
        Assert.Equal("Error", field.Status);
    }

    [Fact]
    public void Field_Should_MaskTheValue_When_TheTokenIsASecret()
    {
        TreeNodeViewModel.SetToken("Sanity", "_SmtpPassword", "hunter2", TokenLayer.Global);

        var field = Mail(new ActionConfig { Body = "pw=[_SmtpPassword]" }).BodyField;

        Assert.Equal("pw=" + TokenDisplay.Mask, field.ResolvedText);
        Assert.DoesNotContain(field.Segments, s => s.Text.Contains("hunter2") || s.Tooltip.Contains("hunter2"));
    }

    [Fact]
    public void AttachmentField_Should_ListEachFileWithItsState_When_SomeAreMissing()
    {
        TokenFieldVM.Probe = path => path == @"C:\Logs\a.log" ? new MailFileProbe(true, 2048) : new MailFileProbe(false, null);

        var field = Mail(new ActionConfig { Attachment = @"C:\Logs\a.log; C:\Logs\gone.log" }).AttachmentField;

        Assert.Equal(["found (2 KB)", "not found"], field.Files.Select(f => f.StateText));
        Assert.Equal("Total 2 KB", field.TotalSizeText);
        Assert.Equal("Warn", field.Status);
        Assert.False(field.IsOverSizeLimit);
    }

    [Fact]
    public void AttachmentField_Should_WarnAboutSize_When_TheTotalIsOver10MB()
    {
        TokenFieldVM.Probe = _ => new MailFileProbe(true, 6L * 1024 * 1024);

        var field = Mail(new ActionConfig { Attachment = @"C:\a.zip,C:\b.zip" }).AttachmentField;

        Assert.True(field.IsOverSizeLimit);
        Assert.Equal("Total 12.0 MB", field.TotalSizeText);
        Assert.Equal("Warn", field.Status);
    }

    [Fact]
    public void Field_Should_Refresh_When_TheRawValueChanges()
    {
        var node = Mail(new ActionConfig { Cc = "" });

        node.Cc = "a@x.com;b@x.com";

        Assert.Equal("Cc: 2 recipients", node.CcField.CountText);
    }

    [Fact]
    public void Field_Should_Resolve_When_ThePipelineValuesArriveLater()
    {
        var node = Mail(new ActionConfig { To = "[_EmailCheck]" });
        Assert.Equal("Error", node.ToField.Status);

        TreeNodeViewModel.SetToken("Sanity", "_EmailCheck", "a@x.com;b@x.com", TokenLayer.Profile);
        node.RefreshResolvedTextRecursive();

        Assert.Equal("Ok", node.ToField.Status);
        Assert.Equal("To: 2 recipients", node.ToField.CountText);
    }

    [Fact]
    public void PasswordField_Should_MaskTheValue_When_TheTokenNameDoesNotLookSecret()
    {
        TreeNodeViewModel.SetToken("Sanity", "_SvcLogin", "hunter2", TokenLayer.Profile);

        var field = Mail(new ActionConfig { Password = "[_SvcLogin]" }).PasswordField;

        Assert.Equal(TokenDisplay.Mask, field.ResolvedText);
        Assert.DoesNotContain(field.Segments, s => s.Text.Contains("hunter2") || s.Tooltip.Contains("hunter2"));
        Assert.Equal("Ok", field.Status);
    }

    [Fact]
    public void UserNameField_Should_Resolve_When_TheTokenIsSet()
    {
        TreeNodeViewModel.SetToken("Sanity", "_SvcUser", @"DOMAIN\svc", TokenLayer.Global);
        var node = Mail(new ActionConfig { UserName = "[_SvcUser]" });

        Assert.Equal(@"DOMAIN\svc", node.UserNameField.ResolvedText);

        node.UserName = "[_Other]";
        Assert.Equal("[_Other] not set", node.UserNameField.ResolvedText);
    }

    [Fact]
    public void SourceText_Should_NameTheRun_When_ViewingARunsValues()
    {
        var node = Mail(new ActionConfig { Title = "x" });
        Assert.Equal("Resolved for Sanity's Initialize values", node.TitleField.SourceText);

        TreeNodeViewModel.SetSessionValues("Sanity", "3f2a1c", new Dictionary<string, string>());
        node.RefreshResolvedTextRecursive();

        Assert.Equal("Values used in run 3f2a1c", node.TitleField.SourceText);
        Assert.Equal("Values used in run 3f2a1c", node.TitleField.StatusText);
    }
}
