using System.IO;
using System.Text;

namespace TestControllerGrpc.Tests.Ui;

/// <summary>
/// Source files must be UTF-8 with no U+FFFD. A Windows-1252 file compiles fine until a UTF-8 tool re-saves it,
/// which turns every dash into a permanent replacement character that users then see in logs and dialogs (BACKLOG P3).
/// </summary>
public sealed class SourceEncodingTests
{
    private static readonly string[] Roots =
    [
        "TestControllerGrpc", "TestControllerGrpc.Core", "TestController.Api", "TestController.WebApi",
        "TestControllerGrpc.Tests", "TestController.WebApi.Tests", Path.Combine("TestController.WebClient", "src"),
        "TestAgentGrpc", "TestAgentDisplay", "TestController.Persistence", "TestController.Reporting",
        "TestController.Impact", "TestController.Dashboard",
    ];

    private static readonly string[] Extensions = [".cs", ".xaml", ".ts", ".tsx"];

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TestAgentSolution.sln")))
            dir = dir.Parent;

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static IEnumerable<string> SourceFiles()
    {
        var root = RepoRoot();
        foreach (var sub in Roots)
        {
            var dir = Path.Combine(root, sub);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var parts = file.Split(Path.DirectorySeparatorChar);
                if (parts.Contains("bin") || parts.Contains("obj") || parts.Contains("node_modules")) continue;
                if (Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) yield return file;
            }
        }
    }

    [Fact]
    public void SourceFiles_Should_BeValidUtf8WithoutReplacementChars_When_Scanned()
    {
        var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var bad = new List<string>();

        foreach (var file in SourceFiles())
        {
            string text;
            try { text = strict.GetString(File.ReadAllBytes(file)); }
            catch (DecoderFallbackException) { bad.Add($"{file}: not valid UTF-8 (save it as UTF-8)"); continue; }

            if (text.Contains('\uFFFD')) bad.Add($"{file}: contains U+FFFD (a character lost in an encoding round-trip)");
        }

        Assert.True(bad.Count == 0, string.Join(Environment.NewLine, bad));
    }

    /// <summary>
    /// UTF-8 read as Windows-1252 and saved again (an em dash becomes three characters, a middle dot two) is still valid UTF-8,
    /// so the check above cannot see it. A run of non-ASCII characters that maps back through 1252 to valid UTF-8 is that.
    /// </summary>
    [Fact]
    public void SourceFiles_Should_HaveNoDoubleEncodedCharacters_When_Scanned()
    {
        var bad = new List<string>();

        foreach (var file in SourceFiles())
        {
            var lines = File.ReadAllLines(file, Encoding.UTF8);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (System.Text.RegularExpressions.Match run in NonAscii.Matches(lines[i]))
                {
                    if (TryUndoDoubleEncoding(run.Value, out var intended))
                        bad.Add($"{file}({i + 1}): \"{run.Value}\" should be \"{intended}\"");
                }
            }
        }

        Assert.True(bad.Count == 0, string.Join(Environment.NewLine, bad));
    }

    [Theory]
    [InlineData("\u00E2\u20AC\u201D", "\u2014")] // em dash
    [InlineData("\u00C2\u00B7", "\u00B7")]        // middle dot
    [InlineData("\u00E2\u20AC\u00A2", "\u2022")] // bullet
    [InlineData("\u00E2\u20AC\u00A6", "\u2026")] // ellipsis
    [InlineData("\u00E2\u2022\u0090", "\u2550")] // box drawing, via an undefined 1252 byte
    public void TryUndoDoubleEncoding_Should_RecoverTheCharacter_When_TheTextIsDoubleEncoded(string garbled, string expected)
    {
        Assert.True(TryUndoDoubleEncoding(garbled, out var intended));
        Assert.Equal(expected, intended);
    }

    [Theory]
    [InlineData("—")]
    [InlineData("·—")]
    [InlineData("é")]
    [InlineData("▸")]
    public void TryUndoDoubleEncoding_Should_LeaveRealText_When_ItIsNotDoubleEncoded(string text)
    {
        Assert.False(TryUndoDoubleEncoding(text, out _));
    }

    private static readonly System.Text.RegularExpressions.Regex NonAscii = new(@"[^\u0000-\u007F]{2,}");

    private static readonly Encoding Cp1252 = CreateCp1252();

    private static Encoding CreateCp1252()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    internal static bool TryUndoDoubleEncoding(string run, out string intended)
    {
        intended = "";
        var bytes = new List<byte>(run.Length);
        foreach (var c in run)
        {
            // 1252 leaves 0x81/0x8D/0x8F/0x90/0x9D undefined; a mis-decode keeps them as the C1 control of the same value.
            if (c is >= '\u0080' and <= '\u009F') { bytes.Add((byte)c); continue; }
            try { bytes.AddRange(Cp1252.GetBytes(c.ToString())); }
            catch (EncoderFallbackException) { return false; }
        }

        try { intended = StrictUtf8.GetString(bytes.ToArray()); }
        catch (DecoderFallbackException) { return false; }
        return intended != run;
    }
}
