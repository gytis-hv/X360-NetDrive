using System.Collections.Concurrent;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>
/// Makes scans that build hash indexes take turns, one gate for each physical disk: a spinning disk that serves two
/// sequential readers seeks between them, so images on it are hashed one (or <c>workers</c>) at a time, while images
/// on another disk are hashed at the same time and each disk is read at its own speed.
/// </summary>
internal sealed class HashGates(int workers, Func<string, string>? driveOf = null)
{
    private readonly Func<string, string> driveOf = driveOf ?? PhysicalDrive.KeyOf;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);

    /// <summary>The gate for the disk that holds <paramref name="path"/>.</summary>
    public SemaphoreSlim For(string path) =>
        gates.GetOrAdd(driveOf(path), _ => new SemaphoreSlim(workers, workers));

    /// <summary>How many disks images were found on so far.</summary>
    public int Disks => gates.Count;
}
