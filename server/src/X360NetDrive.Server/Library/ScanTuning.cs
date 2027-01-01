namespace X360NetDrive.Server.Library;

/// <summary>
/// How a scan is run, as opposed to what it finds. <see cref="HashWorkers"/> is a real setting; the rest exist
/// to measure the scan, so that one phase or a handful of images can be timed without scanning a whole
/// library, and none of them may change what a normal scan exposes.
/// </summary>
public sealed record ScanTuning
{
    public const int MaxHashWorkers = 16;

    /// <summary>
    /// Hash indexes built at once on each physical disk (images on different disks always go on together). One keeps
    /// a spinning disk reading a single image sequentially; more can help on solid-state or network storage, where a
    /// single reader does not reach the device's speed.
    /// </summary>
    public int HashWorkers { get; init; } = 1;

    /// <summary>Which disk a file is on, for the hash gates; the system is asked unless a test says otherwise.</summary>
    internal Func<string, string>? DriveOf { get; init; }

    /// <summary>
    /// Reads images to hash them through the operating system's file cache, as a scan once always did. By default (on Windows)
    /// they are read without it, which is as fast and does not fill the cache with images that are never read again.
    /// </summary>
    public bool CachedReads { get; init; }

    /// <summary>Only ISOs whose path (relative to the library root) contains this text, ignoring case.</summary>
    public string? IsoFilter { get; init; }

    /// <summary>ISOs to leave out from the start of the sorted list, after filtering.</summary>
    public int SkipIsos { get; init; }

    /// <summary>
    /// Reads no image data to build a hash index: an image without a saved index gets a placeholder. Everything
    /// else is real, so the rest of a library-sized scan can be timed without hashing terabytes. A library
    /// opened this way must not be served.
    /// </summary>
    public bool SkipHashing { get; init; }

    /// <summary>Leaves out GOD packages and loose content, so only the ISOs are scanned.</summary>
    public bool SkipGodRoot { get; init; }

    /// <summary>
    /// Whether the scan sees only part of the library. Such a scan must not delete cache files that the rest
    /// of the library would have used.
    /// </summary>
    internal bool IsPartial => IsoFilter is not null || SkipIsos > 0 || SkipHashing;
}
