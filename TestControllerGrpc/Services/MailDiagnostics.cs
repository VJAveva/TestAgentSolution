using System.IO;
using System.Net.Mail;

namespace TestControllerGrpc.Services;

/// <summary>What a SendMail failure needs to say so IT can act on it. Never includes credentials.</summary>
internal static class MailDiagnostics
{
    /// <summary>Attachment / Embed paths, separated by ',' or ';', trimmed.</summary>
    internal static string[] SplitPaths(string? value) => [.. MailLists.Split(value)];

    /// <summary>Sets our own Message-ID (SmtpClient sets none), so IT can find the mail in the server's logs. Returns it.</summary>
    internal static string StampMessageId(MailMessage message)
    {
        var host = message.From?.Host is { Length: > 0 } h ? h : Environment.MachineName;
        var id = $"<testcontroller.{DateTime.UtcNow:yyyyMMddHHmmss}.{Guid.NewGuid():N}@{host}>";
        message.Headers["Message-ID"] = id;
        return id;
    }

    /// <summary>The "Sent" log line: what IT needs to trace a mail that never arrived.</summary>
    internal static string DescribeSent(string messageId, string server, int port, MailMessage message) =>
        $"Sent {messageId} via {server}:{port} to {string.Join(", ", message.To.Concat(message.CC).Select(a => a.Address))}"
        + $" | Subject: {message.Subject}";

    /// <summary>Attachment / Embed paths that do not exist, labelled by field.</summary>
    internal static List<string> MissingFiles(string? attachment, string? embed)
    {
        var missing = new List<string>();
        foreach (var (field, value) in new[] { ("Attachment", attachment), ("Embed", embed) })
        {
            foreach (var path in SplitPaths(value))
                if (!File.Exists(path)) missing.Add($"{field} file not found: {path}");
        }
        return missing;
    }

    /// <summary>Attachment and Embed paths that do not exist, in field order.</summary>
    internal static List<string> MissingPaths(string? attachment, string? embed) =>
        [.. SplitPaths(attachment).Concat(SplitPaths(embed)).Where(p => !File.Exists(p))];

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
