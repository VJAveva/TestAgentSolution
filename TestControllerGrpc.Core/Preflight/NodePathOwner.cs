namespace TestControllerGrpc.Core.Preflight;

/// <summary>Decides whether a validator node path belongs to a pipeline or template, by exact name.</summary>
internal static class NodePathOwner
{
    /// <summary>
    /// True when <paramref name="path"/> is <paramref name="owner"/> (e.g. <c>WatchItem[SP2026]</c>) or a node under it.
    /// A substring test is wrong here: 'SP2026' is a substring of 'SP2026R2', so one pipeline would take another's issues.
    /// </summary>
    public static bool Owns(string path, string owner) =>
        path.StartsWith(owner, StringComparison.OrdinalIgnoreCase)
        && (path.Length == owner.Length || path[owner.Length] is '.' or '/');
}
