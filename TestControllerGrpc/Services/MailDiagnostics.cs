using System.IO;
using System.Net.Mail;

namespace TestControllerGrpc.Services;

/// <summary>What a SendMail failure needs to say so IT can act on it. Never includes credentials.</summary>
internal static class MailDiagnostics
{
    /// <summary>Comma-separated Attachment / Embed paths that do not exist, labelled by field.</summary>
    internal static List<string> MissingFiles(string? attachment, string? embed)
    {
        var missing = new List<string>();
        foreach (var (field, value) in new[] { ("Attachment", attachment), ("Embed", embed) })
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            foreach (var path in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (!File.Exists(path)) missing.Add($"{field} file not found: {path}");
        }
        return missing;
    }

    /// <summary>
    /// "SendMail failed via host:port: Failure sending mail. -> Unable to connect ... [SMTP status ...] (attachments: a.trx, b.zip; 3.4 MB total)".
    /// SmtpClient's top message is always "Failure sending mail."; the cause is in the inner exceptions.
    /// </summary>
    internal static string DescribeFailure(Exception ex, string server, int port, IReadOnlyList<FileInfo> attachments)
    {
        var chain = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var text = e.Message.Trim();
            if (text.Length > 0 && !chain.Contains(text)) chain.Add(text);
        }

        var status = ex switch
        {
            SmtpFailedRecipientException r => $" [SMTP status {r.StatusCode}, recipient {r.FailedRecipient}]",
            SmtpException s when s.StatusCode != SmtpStatusCode.GeneralFailure => $" [SMTP status {s.StatusCode}]",
            _ => "",
        };

        var files = attachments.Count == 0
            ? " (no attachments)"
            : $" (attachments: {string.Join(", ", attachments.Select(a => a.Name))}; {FormatSize(attachments.Sum(a => a.Length))} total)";

        var text2 = $"SendMail failed via {server}:{port}: {string.Join(" -> ", chain)}{status}{files}";
        return SecurityRedactor.Redact(text2) ?? text2;
    }

    internal static string FormatSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        >= 1024 => $"{bytes / 1024.0:F0} KB",
        _ => $"{bytes} bytes",
    };
}
