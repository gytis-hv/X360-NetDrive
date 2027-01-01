namespace X360NetDrive.Server.Storage;

/// <summary>
/// Process-wide counts of the work done on source files (the library's own files, not the cache), so a scan
/// can report what each phase cost in file opens and reads. On a spinning disk the number of reads says more
/// about a phase than its byte count does: each scattered one is a seek.
/// </summary>
internal static class SourceIo
{
    private static long opens;
    private static long reads;
    private static long bytes;

    /// <summary>Set only while reads are being traced; each read costs one extra clock reading then.</summary>
    internal static ReadTracer? Tracer { get; set; }

    internal static void Opened() => Interlocked.Increment(ref opens);

    internal static void Read(int count)
    {
        Interlocked.Increment(ref reads);
        Interlocked.Add(ref bytes, count);
    }

    public static Snapshot Take() =>
        new(Interlocked.Read(ref opens), Interlocked.Read(ref reads), Interlocked.Read(ref bytes));

    public readonly record struct Snapshot(long Opens, long Reads, long Bytes)
    {
        public static Snapshot operator -(Snapshot later, Snapshot earlier) =>
            new(later.Opens - earlier.Opens, later.Reads - earlier.Reads, later.Bytes - earlier.Bytes);
    }
}
