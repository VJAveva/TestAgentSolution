namespace TestControllerGrpc.Core.Maintenance;

/// <summary>Plain meanings for the Windows Update errors operators actually hit; anything else points at the log.</summary>
public static class WindowsUpdateErrors
{
    private static readonly Dictionary<string, string> Meanings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0x80244007"] = "WSUS rejected the sync (catalogue too large) - fix on the WSUS server: decline superseded updates and run a cleanup",
        ["0x80244010"] = "WSUS needs more round trips than it allows - run a WSUS cleanup",
        ["0x8024402C"] = "cannot reach the update server - its name did not resolve (proxy/DNS)",
        ["0x80240438"] = "no update server configured or reachable",
        ["0x80072EE2"] = "timed out reaching the update server",
        ["0x80244022"] = "the update server is busy (HTTP 503) - try again later",
        ["0x8024401C"] = "the update server did not answer in time",
    };

    /// <summary>"Scan failed: cannot reach the update server ... (0x8024402C)", or "HRESULT 0x... (see log)" for an unknown code.</summary>
    public static string Describe(string? hresult, string? rawMessage)
    {
        if (string.IsNullOrWhiteSpace(hresult) || hresult == "0x00000000")
            return string.IsNullOrWhiteSpace(rawMessage) ? "Update search failed (see log)." : rawMessage.Trim();
        return Meanings.TryGetValue(hresult, out var meaning)
            ? $"{char.ToUpperInvariant(meaning[0])}{meaning[1..]} ({hresult.ToUpperInvariant().Replace("0X", "0x")})."
            : $"HRESULT {hresult.ToUpperInvariant().Replace("0X", "0x")} (see log).";
    }
}
