using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TestControllerGrpc.Controls;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels;

namespace TestControllerGrpc.Tests.Ui;

/// <summary>Loads the real TokenField XAML with the app theme and checks what it draws, not just the view model.</summary>
[Collection("TokenState")]
public class TokenFieldRenderTests : IDisposable
{
    private readonly Func<string, MailFileProbe> _realProbe = TokenFieldVM.Probe;

    public TokenFieldRenderTests()
    {
        TreeNodeViewModel.ClearTokenScopes();
        TreeNodeViewModel.ClearSessionValues();
    }

    public void Dispose()
    {
        TokenFieldVM.Probe = _realProbe;
        TreeNodeViewModel.ClearTokenScopes();
        TreeNodeViewModel.ClearSessionValues();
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

    /// <summary>Lays the control out at Node Properties width; set TOKENFIELD_PNG to a folder to save a picture.</summary>
    private static List<string> Render(TokenFieldVM vm, string name)
    {
        var control = new TokenField { DataContext = vm, Width = 420 };
        var host = new Border { Background = (Brush)Application.Current.FindResource("CardBg"), Padding = new Thickness(8), Child = control };
        host.Measure(new Size(436, double.PositiveInfinity));
        host.Arrange(new Rect(host.DesiredSize));
        host.UpdateLayout();

        if (Environment.GetEnvironmentVariable("TOKENFIELD_PNG") is { Length: > 0 } folder)
        {
            var bitmap = new RenderTargetBitmap((int)host.ActualWidth, (int)host.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(host);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, name + ".png"));
            png.Save(file);
        }

        return Visible(host).OfType<TextBlock>()
            .Select(t => string.Concat(t.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text)) is { Length: > 0 } runs ? runs : t.Text)
            .Where(t => !string.IsNullOrEmpty(t))
            .ToList();
    }

    private static IEnumerable<DependencyObject> Visible(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            // IsVisible is false for everything outside a window, so walk by Visibility.
            if (child is UIElement { Visibility: not Visibility.Visible }) continue;
            yield return child;
            foreach (var inner in Visible(child)) yield return inner;
        }
    }

    [Fact]
    public void Render_Should_DrawAChipPerAddressAndTheCount_When_ToHoldsThree()
    {
        TreeNodeViewModel.SetToken("Sanity", "_EmailCheck", "a@x.com, b@y.com; nobody", TokenLayer.Pipeline);

        var texts = WpfTestHost.Run(() => Render(Mail(new ActionConfig { To = "[_EmailCheck]" }).ToField, "to"));

        Assert.Contains("a@x.com", texts);
        Assert.Contains("b@y.com", texts);
        Assert.Contains("nobody", texts);
        Assert.Contains("To: 3 recipients", texts);
        Assert.Contains("\u2717", texts);
    }

    [Fact]
    public void Render_Should_DrawEachFileWithItsStateAndTheSizeWarning_When_Over10MB()
    {
        TokenFieldVM.Probe = path => path.EndsWith("big.zip", StringComparison.Ordinal)
            ? new MailFileProbe(true, 11L * 1024 * 1024)
            : new MailFileProbe(false, null);

        var texts = WpfTestHost.Run(() =>
            Render(Mail(new ActionConfig { Attachment = @"C:\Logs\big.zip; C:\Logs\gone.log" }).AttachmentField, "files"));

        Assert.Contains("found (11.0 MB)", texts);
        Assert.Contains("not found", texts);
        Assert.Contains("Total 11.0 MB", texts);
        Assert.Contains(texts, t => t.StartsWith("\u26A0 Over 10 MB", StringComparison.Ordinal));
    }

    [Fact]
    public void Render_Should_DrawNotSetAndTheMaskedPassword_When_Resolving()
    {
        TreeNodeViewModel.SetToken("Sanity", "_SvcLogin", "hunter2", TokenLayer.Profile);
        var node = Mail(new ActionConfig { Title = "Run [_BuildNumber]", Password = "[_SvcLogin]" });

        var title = WpfTestHost.Run(() => Render(node.TitleField, "title"));
        var password = WpfTestHost.Run(() => Render(node.PasswordField, "password"));

        Assert.Contains("Run [_BuildNumber] not set", title);
        Assert.Contains(TokenDisplay.Mask, password);
        Assert.DoesNotContain(password, t => t.Contains("hunter2", StringComparison.Ordinal));
    }
}
