using System.Net.Mail;
using System.Text.RegularExpressions;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Services;

/// <summary>A recipient as the editor shows it and the sender uses it.</summary>
/// <param name="Problem">Null when the address can be sent to; otherwise why it cannot.</param>
public sealed record MailRecipient(string Text, string? Problem)
{
    public bool IsValid => Problem is null;
}

public enum MailFileState { Found, NotFound, WillBeCreated, Denied, Unresolved }

/// <summary>One Attachment / Embed entry and whether it is there.</summary>
public sealed record MailFileStatus(string Path, MailFileState State, long? SizeBytes);

/// <summary>What the controller can see of a path right now.</summary>
public readonly record struct MailFileProbe(bool Exists, long? SizeBytes, bool Denied = false);

/// <summary>
/// The ONE parser for SendMail's list fields (To, Cc, Attachment, Embed): entries separated by ',' or ';', also when
/// the separators come from a token value. The editor, pre-flight and the sender all use it, so what is shown is
/// what is sent.
/// </summary>
public static class MailLists
{
    /// <summary>Above this total the editor and pre-flight warn: many mail servers refuse larger messages.</summary>
    public const long LargeAttachmentBytes = 10L * 1024 * 1024;

    private static readonly char[] Separators = [',', ';'];
    private static readonly Regex UnresolvedToken = new(@"\[_\w+\]", RegexOptions.Compiled);
    private static readonly Regex PathLike = new(@"(?:[A-Za-z]:\\|\\\\)[^\s""'<>|*?,;]+", RegexOptions.Compiled);

    /// <summary>Entries of a list field, trimmed, empty ones dropped.</summary>
    public static IReadOnlyList<string> Split(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(Separators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>name@domain (a display name in front, "Name &lt;a@b.com&gt;", is allowed).</summary>
    public static bool IsValidAddress(string text)
        => MailAddress.TryCreate(text, out var address) && address.Host.Contains('.') && !address.Host.EndsWith('.');

    /// <summary>Recipients of a resolved To / Cc / From value. An entry that still holds a token is not set, not invalid.</summary>
    public static IReadOnlyList<MailRecipient> Recipients(string? resolved)
        => Split(resolved).Select(entry => new MailRecipient(entry,
            UnresolvedToken.Match(entry) is { Success: true } token ? $"{token.Value} not set"
            : IsValidAddress(entry) ? null
            : "not a valid address")).ToList();

    /// <summary>Adds every entry of <paramref name="resolved"/> to <paramref name="target"/>; returns the entries that cannot be sent to.</summary>
    public static IReadOnlyList<MailRecipient> AddTo(MailAddressCollection target, string? resolved)
    {
        var bad = new List<MailRecipient>();
        foreach (var r in Recipients(resolved))
        {
            if (r.IsValid) target.Add(new MailAddress(r.Text));
            else bad.Add(r);
        }
        return bad;
    }

    /// <summary>
    /// The message for a resolved SendMail action, or the reason it cannot be sent. Nothing is sent to a list
    /// with a bad entry: a mail that silently skips a recipient is worse than one that is not sent.
    /// </summary>
    public static (MailMessage? Message, string? Problem) CreateMessage(ActionConfig resolved)
    {
        var from = Recipients(resolved.From);
        if (from.Count != 1 || !from[0].IsValid)
            return (null, from.Count == 0 ? "SendMail: From is required."
                : from.Count > 1 ? $"SendMail: From must be one address, got {from.Count}."
                : $"SendMail: From '{from[0].Text}' is {from[0].Problem}.");
        if (Split(resolved.To).Count == 0) return (null, "SendMail: To is required.");

        var message = new MailMessage { From = new MailAddress(from[0].Text), Subject = resolved.Title };
        var bad = AddTo(message.To, resolved.To).Select(r => $"To '{r.Text}' ({r.Problem})")
            .Concat(AddTo(message.CC, resolved.Cc).Select(r => $"Cc '{r.Text}' ({r.Problem})"))
            .ToList();
        if (bad.Count == 0) return (message, null);

        message.Dispose();
        return (null, $"SendMail not sent - {string.Join("; ", bad)}.");
    }

    /// <summary>"To: 3 recipients".</summary>
    public static string CountText(string label, int count)
        => $"{label}: {count} recipient{(count == 1 ? "" : "s")}";

    /// <summary>
    /// Each Attachment / Embed entry with its state. A missing file under a folder an earlier step writes to is
    /// "will be created", not "not found".
    /// </summary>
    public static IReadOnlyList<MailFileStatus> InspectFiles(
        string? resolved, Func<string, MailFileProbe> probe, IReadOnlyCollection<string> producedFolders)
        => Split(resolved).Select(path =>
        {
            if (UnresolvedToken.IsMatch(path)) return new MailFileStatus(path, MailFileState.Unresolved, null);
            var seen = probe(path);
            if (seen.Exists) return new MailFileStatus(path, MailFileState.Found, seen.SizeBytes);
            if (IsProduced(path, producedFolders)) return new MailFileStatus(path, MailFileState.WillBeCreated, null);
            return new MailFileStatus(path, seen.Denied ? MailFileState.Denied : MailFileState.NotFound, null);
        }).ToList();

    public static long TotalBytes(IEnumerable<MailFileStatus> files) => files.Sum(f => f.SizeBytes ?? 0);

    /// <summary>Folders named in earlier steps' resolved command lines: where those steps can write files.</summary>
    public static IReadOnlyCollection<string> ProducedFolders(IEnumerable<string?> earlierStepText)
        => earlierStepText
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .SelectMany(t => PathLike.Matches(t!).Select(m => m.Value.TrimEnd('\\', '.')))
            .Where(p => p.Length > 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool IsProduced(string path, IReadOnlyCollection<string> folders)
        => folders.Any(f => path.Equals(f, StringComparison.OrdinalIgnoreCase)
                            || path.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase));

    /// <summary>"1.2 MB", "340 KB", "12 B".</summary>
    public static string Size(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / 1024d / 1024d:0.0} MB",
        >= 1024 => $"{bytes / 1024d:0} KB",
        _ => $"{bytes} B",
    };
}
