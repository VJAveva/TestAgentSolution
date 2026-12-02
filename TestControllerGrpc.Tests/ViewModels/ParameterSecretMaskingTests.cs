using System.IO;
using System.Xml.Linq;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels;

namespace TestControllerGrpc.Tests.ViewModels;

/// <summary>Node Properties > Parameters: secret values are masked unless an administrator asks to see them, and never logged.</summary>
[Collection("TokenState")] // the redactor's registered values are process-wide
public sealed class ParameterSecretMaskingTests : IDisposable
{
    private const string Secret = "hunter2xyz";

    public ParameterSecretMaskingTests() => SecurityRedactor.ClearSecretValues();

    public void Dispose() => SecurityRedactor.ClearSecretValues();

    [Theory]
    [InlineData("_VCloudPassword")]
    [InlineData("_ClientSecret")]
    [InlineData("_ApiToken")]
    [InlineData("_DbPwd")]
    public void DisplayValue_Should_BeMasked_When_TheKeyNamesASecret(string key)
    {
        var row = new ParameterEntryViewModel { Key = key, Value = Secret };

        Assert.True(row.IsMasked);
        Assert.Equal(TokenDisplay.Mask, row.DisplayValue);
        Assert.Equal(Secret, row.Value); // the file keeps the real value
    }

    [Fact]
    public void DisplayValue_Should_ShowTheValue_When_TheKeyIsNotSecret()
    {
        var row = new ParameterEntryViewModel { Key = "_DropLocation", Value = @"\\share\b" };

        Assert.False(row.IsMasked);
        Assert.Equal(@"\\share\b", row.DisplayValue);
    }

    [Fact]
    public void DisplayValue_Should_StayEmpty_When_ASecretHasNoValue()
    {
        Assert.Equal("", new ParameterEntryViewModel { Key = "_VCloudPassword", Value = "" }.DisplayValue);
    }

    [Fact]
    public void Masking_Should_Follow_When_AKeyIsRenamedToASecret()
    {
        var row = new ParameterEntryViewModel { Key = "_NewKey", Value = Secret };
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        row.Key = "_NewPassword";

        Assert.Equal(TokenDisplay.Mask, row.DisplayValue);
        Assert.Contains(nameof(ParameterEntryViewModel.DisplayValue), changed);
    }

    [Fact]
    public void ShowSecrets_Should_RevealEveryRow_When_TheUserIsAnAdministrator()
    {
        var rows = new[] { new ParameterEntryViewModel { Key = "_VCloudPassword", Value = Secret } };

        Assert.True(ParameterGridSecrets.Apply(rows, reveal: true, isAdministrator: true));
        Assert.Equal(Secret, rows[0].DisplayValue);

        Assert.False(ParameterGridSecrets.Apply(rows, reveal: false, isAdministrator: true));
        Assert.Equal(TokenDisplay.Mask, rows[0].DisplayValue);
    }

    [Fact]
    public void ShowSecrets_Should_StayMasked_When_TheUserIsNotAnAdministrator()
    {
        var rows = new[] { new ParameterEntryViewModel { Key = "_VCloudPassword", Value = Secret, IsRevealed = true } };

        Assert.False(ParameterGridSecrets.Apply(rows, reveal: true, isAdministrator: false));
        Assert.Equal(TokenDisplay.Mask, rows[0].DisplayValue);
    }

    [Fact]
    public void Log_Should_NeverShowASecret_When_ItWasTypedIntoTheGrid()
    {
        var row = new ParameterEntryViewModel { Key = "_VCloudPassword" };
        row.Value = Secret;

        var dir = Path.Combine(Path.GetTempPath(), "param-mask-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var logger = new AppLogger("param-mask-test", dir);
        logger.Info("Action", $@"cmd /c RevertRcloudMachine.bat Pool jvgr1 svc {Secret}");

        Assert.DoesNotContain(Secret, logger.GetRecentEntries().Single().Message);
        Assert.DoesNotContain(Secret, SecurityRedactor.Redact($"Saved _VCloudPassword {Secret}"));
    }

    [Fact]
    public void ParametersGrid_Should_ShowDisplayValueAndEditSecretsInAPasswordBox()
    {
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TestAgentSolution.sln"))) dir = dir.Parent;
        var xaml = XDocument.Load(Path.Combine(dir!.FullName, "TestControllerGrpc", "Views", "MainWindow.xaml"));

        var grid = xaml.Descendants(p + "DataGrid")
            .Single(g => ((string?)g.Attribute("ItemsSource") ?? "").Contains("ParameterFileEntries"));
        var value = grid.Descendants(p + "DataGridTemplateColumn").Single(c => (string?)c.Attribute("Header") == "Value");

        var shown = value.Element(p + "DataGridTemplateColumn.CellTemplate")!.Descendants(p + "TextBlock").Single();
        Assert.Equal("{Binding DisplayValue}", (string?)shown.Attribute("Text"));

        var editor = value.Element(p + "DataGridTemplateColumn.CellEditingTemplate")!;
        var password = editor.Descendants(p + "PasswordBox").Single();
        Assert.Contains("IsMasked", (string?)password.Attribute("Visibility"));
        Assert.Contains("IsMasked", (string?)editor.Descendants(p + "TextBox").Single().Attribute("Visibility"));
        Assert.DoesNotContain(grid.Descendants(p + "DataGridTextColumn"),
            c => ((string?)c.Attribute("Binding") ?? "").Contains("Binding Value"));
    }
}
