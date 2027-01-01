using System.Diagnostics;
using X360NetDrive.Server.God;

namespace X360NetDrive.Server.Library;

/// <summary>What an ISO that is being indexed is doing.</summary>
public enum ScanActivityState
{
    /// <summary>Reading its metadata, or finding out whether it needs a hash index.</summary>
    Opening,
    /// <summary>Needs a hash index and is waiting for its turn to read the disk.</summary>
    Queued,
    /// <summary>Reading the whole image to build its hash index.</summary>
    Hashing
}

/// <summary>One ISO that is being indexed right now. <see cref="HashedBytes"/> counts up to <see cref="HashBytes"/> while hashing.</summary>
public sealed record ScanActivity(string Source, long SourceBytes, ScanActivityState State, long HashedBytes, long HashBytes);

/// <summary>
/// A consistent reading of <see cref="ScanProgress"/>. <see cref="HashBytesExpected"/> and <see cref="Eta"/> are
/// estimates: whether an image still to come needs hashing is unknown until it is reached, so it is assumed to
/// be as likely as it was for the images reached so far.
/// </summary>
public sealed record ScanProgressSnapshot(int Done, int Total, long DoneBytes, long TotalBytes, long HashedBytes,
    long HashBytesExpected, double? HashBytesPerSecond, TimeSpan? Eta, TimeSpan Elapsed,
    IReadOnlyList<ScanActivity> Active)
{
    /// <summary>Whether any image has needed hashing so far, which is what makes an ETA meaningful.</summary>
    public bool IsHashing => HashedBytes > 0 || Active.Any(a => a.HashBytes > 0);
}

/// <summary>
/// How far the ISO scan has come: counted in images, in bytes, and in bytes of hashing, which is what takes the
/// time on a library that has not been seen before. Read by the health endpoint and the scan display while the
/// library is opening; written by the indexer.
/// </summary>
public sealed class ScanProgress
{
    /// <summary>The rate is taken over about this much hashing time, so it follows the disk slowing towards its inner tracks.</summary>
    private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(1);

    private readonly object gate = new();
    private readonly Stopwatch clock = new();
    private readonly List<Activity> active = [];
    private readonly Queue<(long Ticks, long Bytes)> samples = new();
    private int total;
    private int done;
    private long totalBytes;
    private long doneBytes;
    private long decidedBytes;
    private long hashBytes;
    private long hashedBytes;
    private int hashing;
    private long hashingSince;
    private long hashingTicks;
    private long lastSample;
    private bool[] finished = [];
    private int prefix;

    public int Total { get { lock (gate) return total; } }
    public int Done { get { lock (gate) return done; } }
    public long TotalBytes { get { lock (gate) return totalBytes; } }
    public long DoneBytes { get { lock (gate) return doneBytes; } }

    /// <summary>
    /// How many images from the start of the list (in the order they are applied) are done, with their hash indexes
    /// saved. Images finish out of order, so this is the length of the unbroken run of them, not their count.
    /// </summary>
    public int CompletedPrefix { get { lock (gate) return prefix; } }

    public ScanProgressSnapshot Snapshot()
    {
        lock (gate)
        {
            long now = HashingTicks();
            double? rate = Rate(now);
            // Images not reached yet need hashing as often as the ones reached so far did.
            double share = decidedBytes > 0 ? (double)hashBytes / decidedBytes : 1;
            long expected = hashBytes + (long)(Math.Max(0, totalBytes - decidedBytes) * share);
            TimeSpan? eta = rate is > 0 && hashedBytes > 0
                ? TimeSpan.FromSeconds(Math.Max(0, expected - hashedBytes) / rate.Value)
                : null;
            if (done == total && total > 0)
                eta = TimeSpan.Zero;
            return new ScanProgressSnapshot(done, total, doneBytes, totalBytes, hashedBytes, expected, rate, eta,
                clock.Elapsed, [.. active.Select(a => a.ToPublic())]);
        }
    }

    /// <summary>Starts counting: <paramref name="count"/> images of <paramref name="bytes"/> bytes altogether.</summary>
    internal void Begin(int count, long bytes = 0)
    {
        lock (gate)
        {
            total = count;
            totalBytes = bytes;
            finished = new bool[count];
            prefix = 0;
            clock.Restart();
        }
    }

    /// <summary>
    /// Notes that an image is being indexed; <paramref name="ordinal"/> is its place in the list begun with
    /// <see cref="Begin"/> (negative for an image that is not part of it). Dispose the result when that is over,
    /// however it ended.
    /// </summary>
    internal Activity Enter(string source, long sourceBytes, int ordinal = -1)
    {
        var entry = new Activity(this, source, sourceBytes, ordinal);
        lock (gate)
            active.Add(entry);
        return entry;
    }

    private long HashingTicks() =>
        hashingTicks + (hashing > 0 ? Stopwatch.GetTimestamp() - hashingSince : 0);

    /// <summary>Bytes per second of hashing time (time when nothing was being hashed does not count), recently.</summary>
    private double? Rate(long nowTicks)
    {
        if (samples.Count == 0)
            return null;
        var oldest = samples.Peek();
        double seconds = (double)(nowTicks - oldest.Ticks) / Stopwatch.Frequency;
        long bytes = hashedBytes - oldest.Bytes;
        return seconds > 0.05 && bytes > 0 ? bytes / seconds : null;
    }

    private void Sample()
    {
        long now = HashingTicks();
        // Keep one sample about every second, and drop the ones that fell out of the window.
        if (samples.Count == 0 || now - lastSample >= SampleEvery.TotalSeconds * Stopwatch.Frequency)
        {
            samples.Enqueue((now, hashedBytes));
            lastSample = now;
        }
        while (samples.Count > 2 && now - samples.Peek().Ticks > RateWindow.TotalSeconds * Stopwatch.Frequency)
            samples.Dequeue();
    }

    /// <summary>One image being indexed. Tells the progress when it needs a hash index, how that goes, and when it is done.</summary>
    internal sealed class Activity : IIndexBuildObserver, IDisposable
    {
        private readonly ScanProgress owner;
        private readonly string source;
        private readonly long sourceBytes;
        private readonly int ordinal;
        private ScanActivityState state;
        private long queuedBytes;
        private long scanned;
        private bool decided;
        private bool counting;
        private bool left;

        internal Activity(ScanProgress owner, string source, long sourceBytes, int ordinal) =>
            (this.owner, this.source, this.sourceBytes, this.ordinal) = (owner, source, sourceBytes, ordinal);

        /// <summary>A hash index has to be built for <paramref name="bytes"/> bytes; its turn comes when the gate opens.</summary>
        public void Queued(long bytes)
        {
            lock (owner.gate)
            {
                if (left)
                    return;
                queuedBytes = bytes;
                state = ScanActivityState.Queued;
                owner.hashBytes += bytes;
                Decide();
            }
        }

        /// <summary>The gate opened and reading began.</summary>
        public void Started()
        {
            lock (owner.gate)
            {
                if (left || counting)
                    return;
                counting = true;
                state = ScanActivityState.Hashing;
                if (owner.hashing++ == 0)
                    owner.hashingSince = Stopwatch.GetTimestamp();
                if (owner.samples.Count == 0)
                    owner.Sample();
            }
        }

        /// <summary>Another <paramref name="bytes"/> bytes were read and hashed.</summary>
        public void Scanned(long bytes)
        {
            lock (owner.gate)
            {
                if (left)
                    return;
                scanned += bytes;
                owner.hashedBytes += bytes;
                owner.Sample();
            }
        }

        /// <summary>The build ended. If it did not finish, what it counted for is taken back (the image is not hashed after all).</summary>
        public void Ended(bool completed)
        {
            lock (owner.gate)
            {
                if (left)
                    return;
                if (counting)
                {
                    counting = false;
                    if (--owner.hashing == 0)
                        owner.hashingTicks += Stopwatch.GetTimestamp() - owner.hashingSince;
                }
                if (!completed && queuedBytes > 0)
                {
                    owner.hashBytes -= queuedBytes;
                    owner.hashedBytes -= scanned;
                    queuedBytes = 0;
                    scanned = 0;
                }
                state = ScanActivityState.Opening;
            }
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (left)
                    return;
                if (counting)
                    Ended(false);
                Decide();
                left = true;
                owner.active.Remove(this);
                owner.done++;
                owner.doneBytes += sourceBytes;
                if (ordinal >= 0 && ordinal < owner.finished.Length)
                {
                    owner.finished[ordinal] = true;
                    while (owner.prefix < owner.finished.Length && owner.finished[owner.prefix])
                        owner.prefix++;
                }
            }
        }

        private void Decide()
        {
            if (decided)
                return;
            decided = true;
            owner.decidedBytes += sourceBytes;
        }

        internal ScanActivity ToPublic() => new(source, sourceBytes, state, scanned, queuedBytes);
    }
}
