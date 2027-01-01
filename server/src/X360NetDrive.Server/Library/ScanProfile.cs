using System.Collections.Concurrent;
using System.Diagnostics;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>One step of a scan, with the file work it did.</summary>
public sealed record PhaseTiming(string Name, double Milliseconds, long Opens, long Reads, long BytesRead);

/// <summary>
/// What indexing one ISO cost. <c>Index</c> is where its hash index came from: <c>saved</c> (found in the
/// cache), <c>built</c> (the image was read in full), <c>placeholder</c> (not built, see
/// <see cref="ScanTuning.SkipHashing"/>) or <c>none</c> (the image was excluded first).
/// </summary>
public sealed record IsoTiming(string Source, long SourceBytes, bool Excluded, bool MetadataCached, string Index,
    double MetadataMs, double IndexMs, double GateWaitMs, double HashMs, double TotalMs, long HashedBytes);

/// <summary>The phases of opening a library, in the order they run. Names are what reports show.</summary>
public static class ScanPhases
{
    public const string Discovery = "ISO discovery";
    public const string Indexing = "ISO indexing";
    public const string GodRoot = "GOD and STFS discovery";
    public const string Embedded = "embedded content";
    public const string Sweep = "cache sweep";
    public const string Snapshot = "snapshot";
    public const string Catalog = "catalog";
    public const string Volume = "volume";

    public static readonly IReadOnlyList<string> All =
        [Discovery, Indexing, GodRoot, Embedded, Sweep, Snapshot, Catalog, Volume];
}

/// <summary>
/// Collects timings while a library is opened: one record per phase and one per ISO. It is always collected,
/// because it costs a few clock reads per image, and shown only when asked for.
/// </summary>
public sealed class ScanProfile
{
    private readonly object gate = new();
    private readonly List<PhaseTiming> phases = [];
    private readonly ConcurrentQueue<IsoTiming> isos = new();
    private readonly Stopwatch phaseTimer = new();
    private SourceIo.Snapshot phaseStart;
    private bool begun;

    public IReadOnlyList<PhaseTiming> Phases
    {
        get
        {
            lock (gate)
                return [.. phases];
        }
    }

    /// <summary>The ISOs indexed so far, in path order.</summary>
    public IReadOnlyList<IsoTiming> Isos => isos
        .OrderBy(iso => iso.Source, StringComparer.OrdinalIgnoreCase).ThenBy(iso => iso.Source, StringComparer.Ordinal)
        .ToArray();

    /// <summary>The phase that is running now, or null before the scan has begun and after the last one.</summary>
    public string? CurrentPhase
    {
        get
        {
            lock (gate)
                return begun && phases.Count < ScanPhases.All.Count ? ScanPhases.All[phases.Count] : null;
        }
    }

    /// <summary>How long <see cref="CurrentPhase"/> has been running.</summary>
    public TimeSpan CurrentPhaseElapsed
    {
        get
        {
            lock (gate)
                return begun ? phaseTimer.Elapsed : TimeSpan.Zero;
        }
    }

    /// <summary>Called as each phase ends; the scan uses it to log the phase.</summary>
    internal Action<PhaseTiming>? PhaseCompleted { get; set; }

    /// <summary>Whether to log a line as each ISO finishes, so a scan of hours shows what it is doing.</summary>
    internal bool LogEachIso { get; set; }

    /// <summary>Starts timing the first phase. Phases run one after another, never at the same time.</summary>
    internal void Begin()
    {
        lock (gate)
        {
            phaseStart = SourceIo.Take();
            phaseTimer.Restart();
            begun = true;
        }
    }

    /// <summary>Ends the phase that has run since the last mark (or <see cref="Begin"/>) and starts the next.</summary>
    internal void Mark(string name)
    {
        PhaseTiming timing;
        lock (gate)
        {
            var now = SourceIo.Take();
            var used = now - phaseStart;
            timing = new PhaseTiming(name, phaseTimer.Elapsed.TotalMilliseconds, used.Opens, used.Reads, used.Bytes);
            phases.Add(timing);
            phaseStart = now;
            phaseTimer.Restart();
        }
        PhaseCompleted?.Invoke(timing);
    }

    internal void Add(IsoTiming timing) => isos.Enqueue(timing);
}
