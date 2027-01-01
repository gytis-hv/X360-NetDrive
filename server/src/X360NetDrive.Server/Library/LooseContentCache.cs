using System.Text.Json;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>Remembers successful loose-content probes for unchanged files in one source root.</summary>
internal sealed class LooseContentCache
{
    private const string Prefix = "loose-v1-";
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly SemaphoreSlim PublicationGate = new(1, 1);

    private readonly Dictionary<string, Entry> entries;
    private readonly HashSet<string> updated = new(PathComparer);
    private readonly ILogger logger;
    private HashSet<string>? found;
    private bool changed;

    private LooseContentCache(string path, Dictionary<string, Entry> entries, ILogger logger)
    {
        Path = path;
        this.entries = entries;
        this.logger = logger;
    }

    public string Path { get; }

    private sealed record Entry(long Length, long Modified, bool? IsContent, byte[]? Header, PackageDisplayMetadata? Display);

    internal static bool IsEntry(string name, string extension) =>
        name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(extension, StringComparison.Ordinal);

    public static async Task<LooseContentCache> LoadAsync(string directory, string root, ILogger logger,
        CancellationToken cancellationToken)
    {
        string path = System.IO.Path.Combine(directory, $"{Prefix}{Hashing.ShortHex(root, 32)}.json");
        return new LooseContentCache(path, await ReadEntriesAsync(path, logger, cancellationToken), logger);
    }

    private static async Task<Dictionary<string, Entry>> ReadEntriesAsync(string path, ILogger logger,
        CancellationToken cancellationToken)
    {
        Dictionary<string, Entry> entries = new(PathComparer);
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, Entry>>(
                await File.ReadAllBytesAsync(path, cancellationToken));
            if (saved is not null)
                entries = new Dictionary<string, Entry>(saved, PathComparer);
            else
                logger.LogWarning("Loose-content cache {Path} is empty; probing sources again.", path);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            logger.LogWarning(error, "Unable to read loose-content cache {Path}; probing sources again.", path);
        }
        return entries;
    }

    public void Retain(IEnumerable<string> paths)
    {
        found = paths.ToHashSet(PathComparer);
        foreach (string path in entries.Keys.Where(path => !found.Contains(path)).ToArray())
        {
            entries.Remove(path);
            updated.Remove(path);
            changed = true;
        }
    }

    public bool TryGet(LocalVirtualFile file, out StfsHeader? header, out PackageDisplayMetadata? display)
    {
        header = null;
        display = null;
        if (!entries.TryGetValue(file.SourcePath, out var entry) || entry is null ||
            entry.Length != file.Length || entry.Modified != file.LastModified.UtcTicks ||
            (entry.IsContent == false && (entry.Header is not null || entry.Display is not null)) ||
            (entry.IsContent == true && (entry.Header is not { Length: StfsHeader.Size } bytes ||
                !StfsHeader.HasSignature(bytes))) ||
            entry.IsContent is null)
            return false;
        header = entry.Header is { } metadata ? new StfsHeader(metadata) : null;
        if (header is { } contentHeader)
        {
            try
            {
                contentHeader.ValidateFor(file);
            }
            catch (InvalidDataException error)
            {
                logger.LogWarning(error, "Invalid cached STFS header for {Source}; probing the source again.", file.SourcePath);
                header = null;
                return false;
            }
        }
        display = entry.Display;
        return true;
    }

    public void Remember(LocalVirtualFile file, StfsHeader? header, PackageDisplayMetadata? display)
    {
        entries[file.SourcePath] = new Entry(file.Length, file.LastModified.UtcTicks, header is not null,
            header?.Metadata, display);
        updated.Add(file.SourcePath);
        changed = true;
    }

    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (!changed)
            return;
        await PublicationGate.WaitAsync(cancellationToken);
        try
        {
            await PublishAsync(cancellationToken);
        }
        finally
        {
            PublicationGate.Release();
        }
    }

    private async Task PublishAsync(CancellationToken cancellationToken)
    {
        string staging = $"{Path}.{Guid.NewGuid():N}.tmp";
        try
        {
            // Preserve unrelated probes published since this scan loaded the cache.
            var merged = await ReadEntriesAsync(Path, logger, cancellationToken);
            if (found is not null)
                foreach (string path in merged.Keys.Where(path => !found.Contains(path)).ToArray())
                    merged.Remove(path);
            foreach (string path in updated)
                if (entries.TryGetValue(path, out var entry))
                    merged[path] = entry;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            await File.WriteAllBytesAsync(staging, JsonSerializer.SerializeToUtf8Bytes(merged), cancellationToken);
            File.Move(staging, Path, overwrite: true);
            changed = false;
            updated.Clear();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "Unable to save loose-content cache {Path}.", Path);
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "Unable to remove temporary loose-content cache {Path}.", staging);
            }
        }
    }
}
