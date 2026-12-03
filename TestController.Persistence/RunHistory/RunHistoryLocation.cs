namespace TestController.Persistence.RunHistory;

/// <summary>Where run-history.db lives: the controller's Data folder, never Logs (which gets cleared by hand).</summary>
public static class RunHistoryLocation
{
    public const string FileName = "run-history.db";
    public const string DefaultDataFolder = @"C:\TestControllerService\Data";

    private static readonly string[] Sidecars = ["-journal", "-wal", "-shm"];

    /// <summary><c>RunHistory:DatabasePath</c> if set (relative = under the data folder), else the default.</summary>
    public static string Resolve(string? configuredPath, string dataFolder = DefaultDataFolder)
    {
        if (string.IsNullOrWhiteSpace(configuredPath)) return Path.Combine(dataFolder, FileName);
        return Path.IsPathRooted(configuredPath) ? configuredPath : Path.Combine(dataFolder, configuredPath);
    }

    /// <summary>
    /// Moves a database the first build left in the log folder. Never throws: a failed move must not stop the
    /// controller starting. Returns what happened, or null when there was nothing to move.
    /// </summary>
    public static (bool Moved, string Message)? MoveFromLogFolder(string logFolder, string targetPath)
    {
        var legacy = Path.Combine(logFolder, FileName);
        if (!File.Exists(legacy)) return null;
        if (string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase)) return null;
        if (File.Exists(targetPath)) return (false, $"Left {legacy} in place: {targetPath} already exists.");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(targetPath))!);
            File.Move(legacy, targetPath);
            foreach (var suffix in Sidecars)
                if (File.Exists(legacy + suffix)) File.Move(legacy + suffix, targetPath + suffix);
            return (true, $"Moved run history from {legacy} to {targetPath}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, $"Could not move {legacy} to {targetPath}: {ex.Message}");
        }
    }
}
