using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using X360NetDrive.Server.Fat;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Pis;

public enum PiLinkState
{
    Connecting,
    /// <summary>The Pi presents this server's library to its Xbox.</summary>
    Serving,
    /// <summary>The Pi could not be reached, or the connection to it ended.</summary>
    Offline,
    /// <summary>The Pi presents another server's library.</summary>
    Busy,
    /// <summary>The Pi does not hold this server's key.</summary>
    WrongKey,
    /// <summary>The Pi answered but could not present the drive.</summary>
    Failed
}

/// <summary>One Pi as this server last saw it. <see cref="BytesRead"/> counts the current connection.</summary>
public sealed record PiLinkStatus(PiAddress Pi, PiLinkState State, string Detail, DateTimeOffset Since, long BytesRead);

/// <summary>
/// Keeps every Pi supplied with the library. Pis are passive: this server finds them (or is told where
/// they are), connects, proves it holds the key and then answers the Pi's block reads over that
/// connection until it ends, after which it connects again.
/// </summary>
public sealed class PiLinkService(LibraryHost host, SharedKey key, IReadOnlyList<PiAddress> configured, ILogger logger)
{
    /// <summary>
    /// The Xbox sees a drive of fixed size whatever the library holds: one sector under 4 TiB, or the
    /// 16 TiB ceiling of 4 KiB sectors once the library outgrows that.
    /// </summary>
    internal const long StandardDriveBytes = 4L * 1024 * 1024 * 1024 * 1024 - Fat32Disk.SectorSize;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How often to look for Pis and to reconnect those whose connection ended.</summary>
    internal TimeSpan SearchInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long to leave alone a Pi that answered but refused: asking again at once cannot help, and every
    /// refusal is a line in the Pi's log.
    /// </summary>
    internal TimeSpan RefusalInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// While a first scan goes on, newer libraries are published as more images are done (see <see cref="LibraryHost"/>).
    /// A Pi serving an older one is given the newer by hanging up and connecting again, which the Xbox sees as the drive
    /// being unplugged and plugged back in. So it is done only to a Pi whose drive nothing has read for this long (the
    /// console is at the dashboard, not loading a game), and only this often.
    /// </summary>
    internal TimeSpan IdleBeforeSwap { get; init; } = TimeSpan.FromSeconds(60);

    internal TimeSpan MinSessionBeforeSwap { get; init; } = TimeSpan.FromMinutes(2);

    internal TimeSpan SwapCheckInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a Pi found by broadcast stays listed after it stops answering. Its address may have
    /// changed, and the Pi then shows up again under the new one.
    /// </summary>
    internal TimeSpan ForgetAfter { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Finds the Pis on the network; replaced in tests, which have no network to broadcast on.</summary>
    internal Func<SharedKey, CancellationToken, Task<IReadOnlyCollection<PiAddress>>> Find { get; init; } = PiDiscovery.FindAsync;

    private readonly ConcurrentDictionary<PiAddress, Link> links = new();
    private readonly object configurationLock = new();
    private SharedKey currentKey = key;
    private PiAddress[] currentAddresses = configured.ToArray();
    private CancellationTokenSource? activeConfiguration;

    /// <summary>Whether Pis are found by broadcast rather than listed explicitly.</summary>
    public bool Discovers { get { lock (configurationLock) return currentAddresses.Length == 0; } }

    public IReadOnlyList<PiAddress> Configured { get { lock (configurationLock) return currentAddresses.ToArray(); } }

    internal void Reconfigure(SharedKey newKey, IReadOnlyList<PiAddress> addresses)
    {
        lock (configurationLock)
        {
            if (currentKey.Value == newKey.Value && currentAddresses.SequenceEqual(addresses))
                return;
            currentKey = newKey;
            currentAddresses = addresses.ToArray();
            activeConfiguration?.Cancel();
        }
    }

    public IReadOnlyList<PiLinkStatus> Statuses =>
        [.. links.Values.Select(link => link.Status).OrderBy(status => status.Pi.ToString(), StringComparer.Ordinal)];

    internal static long DriveBytes(long diskBytes) =>
        diskBytes > StandardDriveBytes ? Fat32Disk.MaximumDiskBytes : StandardDriveBytes;

    /// <summary>Runs until <paramref name="stopping"/> is signalled and every connection has been closed.</summary>
    public async Task RunAsync(CancellationToken stopping)
    {
        try
        {
            if (!await host.WaitForServableAsync(stopping))
                return; // The library could not be opened: there is nothing to serve.
        }
        catch (Exception)
        {
            return; // Stopped.
        }
        while (!stopping.IsCancellationRequested)
        {
            SharedKey runKey;
            PiAddress[] runAddresses;
            CancellationTokenSource run;
            lock (configurationLock)
            {
                runKey = currentKey;
                runAddresses = currentAddresses;
                activeConfiguration = run = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            }
            try
            {
                await RunConfigurationAsync(runKey, runAddresses, run.Token);
            }
            finally
            {
                lock (configurationLock)
                    activeConfiguration = null;
                run.Dispose();
                links.Clear();
            }
        }
    }

    private async Task RunConfigurationAsync(SharedKey runKey, IReadOnlyList<PiAddress> addresses,
        CancellationToken stopping)
    {
        var sessions = new Dictionary<PiAddress, Task>();
        string? searchFailure = null;
        bool discovers = addresses.Count == 0;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                foreach (var pi in discovers ? await Find(runKey, stopping) : addresses)
                {
                    var link = links.GetOrAdd(pi, address => new Link(address));
                    link.Answered = DateTimeOffset.UtcNow;
                    if (!sessions.TryGetValue(pi, out var session) || session.IsCompleted)
                        sessions[pi] = ServeAsync(link, runKey, stopping);
                }
                if (discovers)
                    Forget(sessions);
                searchFailure = null;
                await Task.Delay(SearchInterval, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // Nothing else connects Pis, so whatever went wrong (no network, an adapter that vanished
                // while it was being listed) the search goes on. A lasting failure is logged once.
                if (searchFailure != ex.Message)
                    logger.LogWarning("Could not look for Pis; still trying: {Reason}", searchFailure = ex.Message);
                await Task.Delay(SearchInterval, stopping).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
        await Task.WhenAll(sessions.Values);
    }

    /// <summary>Drops the Pis that are not being served and have long stopped answering.</summary>
    private void Forget(Dictionary<PiAddress, Task> sessions)
    {
        foreach (var (pi, link) in links)
        {
            if (sessions[pi].IsCompleted && DateTimeOffset.UtcNow - link.Answered > ForgetAfter)
            {
                links.TryRemove(pi, out _);
                sessions.Remove(pi);
            }
        }
    }

    /// <summary>Connects to one Pi and serves it until the connection ends. Never throws.</summary>
    private async Task ServeAsync(Link link, SharedKey runKey, CancellationToken stopping)
    {
        // Held until this Pi is done with it, so a newer library cannot take it away while it is being read.
        using var lease = host.Acquire();
        if (lease is null)
            return;
        var disk = lease.Library.Disk;
        long driveBytes = DriveBytes(disk.Length);
        using var swap = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            // A Pi that loses power without closing the connection is noticed within about half a minute.
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
            await using var stream = await OfferAsync(link, socket, driveBytes, runKey, stopping);
            if (stream is null)
            {
                // The Pi is told at once that nothing more is coming, not left to time the connection out.
                socket.Dispose();
                if (link.Status.State is not PiLinkState.Offline)
                    await Task.Delay(RefusalInterval, stopping);
                return;
            }
            Report(link, PiLinkState.Serving, "Serving the library.");
            link.Touch();
            var watching = WatchForNewerLibraryAsync(link, lease.Generation, swap, stopping);
            try
            {
                await NbdServer.ServeAsync(stream, disk, driveBytes, link.CountRead, logger, swap.Token);
            }
            finally
            {
                swap.Cancel();
                await watching;
            }
            Report(link, PiLinkState.Offline, "The Pi closed the connection.");
        }
        catch (OperationCanceledException) when (swap.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            // Hanging up is what tells the Pi to put the drive away; it is offered the newer library next.
            Report(link, PiLinkState.Offline, "Reconnecting to present more of the library, which indexing has made available.");
        }
        catch (EndOfStreamException)
        {
            Report(link, PiLinkState.Offline, "The Pi closed the connection.");
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Stopping: closing the connection is what tells the Pi to put the drive away.
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException)
        {
            Report(link, PiLinkState.Offline, $"The connection ended: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Serving Pi {Pi} failed.", link.Status.Pi);
            Report(link, PiLinkState.Failed, ex.Message);
        }
    }

    /// <summary>
    /// Ends the connection (by cancelling <paramref name="swap"/>) once a newer library than the one served exists and
    /// the Pi's drive has been left alone for long enough, so the Pi is reconnected to the newest.
    /// </summary>
    private async Task WatchForNewerLibraryAsync(Link link, int generation, CancellationTokenSource swap, CancellationToken stopping)
    {
        long began = Stopwatch.GetTimestamp();
        try
        {
            while (!stopping.IsCancellationRequested && !swap.IsCancellationRequested)
            {
                await Task.Delay(SwapCheckInterval, swap.Token);
                if (host.Generation != generation && Stopwatch.GetElapsedTime(began) >= MinSessionBeforeSwap &&
                    link.IdleFor >= IdleBeforeSwap)
                {
                    swap.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Returns the connection once the Pi has accepted the drive, or null after reporting why not.</summary>
    private async Task<NetworkStream?> OfferAsync(Link link, Socket socket, long driveBytes, SharedKey runKey, CancellationToken stopping)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(HandshakeTimeout);
        try
        {
            await socket.ConnectAsync(link.Status.Pi.Host, link.Status.Pi.Port, deadline.Token);
            var stream = new NetworkStream(socket, ownsSocket: false);
            switch (await PiLink.OfferAsync(stream, runKey, driveBytes, deadline.Token))
            {
                case PiAnswer.Serving:
                    return stream;
                case PiAnswer.Busy:
                    Report(link, PiLinkState.Busy, "The Pi is serving another server's library.");
                    break;
                case PiAnswer.WrongKey:
                    Report(link, PiLinkState.WrongKey, "The Pi holds a different key; update Pi settings or its setup files.");
                    break;
                default:
                    Report(link, PiLinkState.Failed, "The Pi could not start its drive; its log has the reason, which a debug image saves to x360-debug.log.");
                    break;
            }
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            Report(link, PiLinkState.Offline, $"No answer within {HandshakeTimeout.TotalSeconds:0} seconds.");
        }
        catch (SocketException ex)
        {
            Report(link, PiLinkState.Offline, $"Could not connect: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            Report(link, PiLinkState.Failed,
                $"The handshake failed, as it does when the Pi runs another version or the address is not a Pi: {ex.Message}");
        }
        return null;
    }

    /// <summary>Records what happened and logs it once, however often it is retried.</summary>
    private void Report(Link link, PiLinkState state, string detail)
    {
        if (!link.Set(state, detail))
            return;
        if (state is PiLinkState.Serving)
            logger.LogInformation("Pi {Pi}: {Detail}", link.Status.Pi, detail);
        else
            logger.LogWarning("Pi {Pi}: {Detail}", link.Status.Pi, detail);
    }

    private sealed class Link(PiAddress pi)
    {
        private PiLinkStatus status = new(pi, PiLinkState.Connecting, "Connecting.", DateTimeOffset.Now, 0);
        private long bytesRead;

        /// <summary>When the Pi last answered a search. Only the search loop reads or writes it.</summary>
        public DateTimeOffset Answered { get; set; }

        public PiLinkStatus Status => Volatile.Read(ref status) with { BytesRead = Interlocked.Read(ref bytesRead) };

        public void CountRead(int bytes)
        {
            Interlocked.Add(ref bytesRead, bytes);
            Touch();
        }

        private long touched = Stopwatch.GetTimestamp();

        /// <summary>Notes that the Pi's drive is in use now.</summary>
        public void Touch() => Interlocked.Exchange(ref touched, Stopwatch.GetTimestamp());

        /// <summary>How long it is since the Pi last read from the drive (or was connected).</summary>
        public TimeSpan IdleFor => Stopwatch.GetElapsedTime(Interlocked.Read(ref touched));

        /// <summary>Returns false when nothing changed.</summary>
        public bool Set(PiLinkState state, string detail)
        {
            var current = Volatile.Read(ref status);
            if (current.State == state && current.Detail == detail)
                return false;
            if (state == PiLinkState.Serving)
                Interlocked.Exchange(ref bytesRead, 0);
            Volatile.Write(ref status, new PiLinkStatus(current.Pi, state, detail, DateTimeOffset.Now, 0));
            return true;
        }
    }
}
