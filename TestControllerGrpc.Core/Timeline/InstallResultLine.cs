using System.Text.RegularExpressions;

namespace TestControllerGrpc.Core.Timeline;

/// <summary>The last line every install/patch script prints: <c>RESULT status=... machine=... reason="..."</c>.</summary>
public sealed record InstallResultLine(
    string Status,
    string Machine,
    string Build,
    string Components,
    string Setup,
    string Configurator,
    string Duration,
    int? ExitCode,
    string Reason,
    string Log)
{
    private static readonly Regex Pair = new(@"(\w+)=(?:""([^""]*)""|(\S*))", RegexOptions.Compiled);

    public bool IsSuccess => Status is "Success" or "SuccessReboot";

    /// <summary>Setup.exe itself reported success (0, 3010 or 1641), whatever the watcher concluded.</summary>
    public bool SetupSucceeded => Setup is "0" or "3010" or "1641";

    public static InstallResultLine? TryParse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var text = line.Trim();
        var at = text.IndexOf("RESULT status=", StringComparison.Ordinal);
        if (at < 0) return null;

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Pair.Matches(text[(at + "RESULT ".Length)..]))
            values[m.Groups[1].Value] = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;

        string V(string key) => values.TryGetValue(key, out var v) && v != "-" ? v : "";
        return new InstallResultLine(
            V("status"), V("machine"), V("build"), V("components"), V("setup"), V("configurator"), V("duration"),
            int.TryParse(V("exit"), out var exit) ? exit : null, V("reason"), V("log"));
    }

    /// <summary>The last RESULT line in the output; a script prints it last, but other steps may log after it.</summary>
    public static InstallResultLine? FindLast(IEnumerable<string> output)
        => output.Reverse().Select(TryParse).FirstOrDefault(r => r is not null);
}
