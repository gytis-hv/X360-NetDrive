namespace X360NetDrive.Server.Library;

/// <summary>
/// Keeps the cache directory from growing without bound. Files the current library uses are stamped with
/// the current time; a saved hash index or metadata entry is removed only after it has gone unused for a
/// month, so a library whose drive is unplugged for a while does not have to be hashed again. Files left
/// behind by an interrupted scan are removed after a day.
/// </summary>
internal static class CacheJanitor
{
    private static readonly TimeSpan UnusedRetention = TimeSpan.FromDays(30);
    private static readonly TimeSpan InterruptedRetention = TimeSpan.FromDays(1);

    public static void Sweep(string directory, IEnumerable<string> usedFiles, ILogger logger)
    {
        if (!Directory.Exists(directory))
            return;
        var used = usedFiles.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var now = DateTime.UtcNow;
        int removed = 0;
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            try
            {
                string name = Path.GetFileName(path);
                bool saved = IsSaved(name);
                if (saved && used.Contains(Path.GetFullPath(path)))
                {
                    File.SetLastWriteTimeUtc(path, now);
                    continue;
                }
                var limit = saved ? UnusedRetention : IsInterrupted(name) ? InterruptedRetention : (TimeSpan?)null;
                if (limit is null || now - File.GetLastWriteTimeUtc(path) <= limit)
                    continue;
                File.Delete(path);
                removed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // In use or protected: leave it for a later run.
            }
        }
        if (removed > 0)
            logger.LogInformation("Removed {Count} unused cache file(s) from {Directory}", removed, directory);
    }

    private static bool IsSaved(string name) =>
        (name.StartsWith("svod-v1-", StringComparison.Ordinal) && name.EndsWith(".hashes", StringComparison.Ordinal)) ||
        IsoMetadataCache.IsEntry(name, ".json") || LooseContentCache.IsEntry(name, ".json");

    private static bool IsInterrupted(string name) =>
        (name.StartsWith("svod-", StringComparison.Ordinal) && name.EndsWith(".hashes", StringComparison.Ordinal)) ||
        IsoMetadataCache.IsEntry(name, ".tmp") || LooseContentCache.IsEntry(name, ".tmp");
}
