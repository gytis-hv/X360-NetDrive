namespace X360NetDrive.Server.Library;

/// <summary>
/// When a scan that is still going has done enough for a library of what is done so far to be published. Publishing
/// opens the images done so far again from the cache, which is quick but not free, and each one is a moment in which
/// a Pi may have to reconnect.
/// </summary>
/// <param name="CheckInterval">How often to see whether enough more images are done.</param>
/// <param name="MinInterval">The least time between two publications.</param>
/// <param name="MinIsos">The fewest images with which a first library is published, and the least that later ones add (or 2% of all).</param>
public sealed record InterimPolicy(TimeSpan CheckInterval, TimeSpan MinInterval, int MinIsos)
{
    public InterimPolicy() : this(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), 5)
    {
    }
}

/// <summary>
/// Opens the library in the background, so the server can answer health checks and show progress while
/// a large library is still being indexed. Owns the library once it is open.
/// With an <c>openInterim</c> function it also publishes libraries made of the images done so far, so a first
/// scan that takes hours need not keep the whole library from the Pis: see <see cref="Acquire"/>.
/// </summary>
public sealed class LibraryHost : IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private readonly TaskCompletionSource servable = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ILogger? logger;
    private readonly InterimPolicy policy = new();
    private readonly Task publishing = Task.CompletedTask;
    private Entry? current;
    private int generation;
    private bool disposed;
    private bool finalPublished;

    /// <summary>Completes when the library is open; faults if it could not be opened.</summary>
    public Task<GameLibrary> Opening { get; }

    public ScanProgress Progress { get; } = new();

    /// <summary>The library, or null while it is still being indexed (or if indexing failed).</summary>
    public GameLibrary? Library => Opening.IsCompletedSuccessfully ? Opening.Result : null;

    /// <summary>How many libraries were published, interim and final. A Pi serving an older one can be given the newest.</summary>
    public int Generation { get { lock (gate) return generation; } }

    /// <summary>
    /// The newest library, even if it is an interim one that only holds part of the images; null before there
    /// is one. For describing what is available; to serve it use <see cref="Acquire"/>.
    /// </summary>
    public GameLibrary? Newest { get { lock (gate) return current?.Library; } }

    public LibraryHost(Func<ScanProgress, CancellationToken, Task<GameLibrary>> open,
        Func<int, CancellationToken, Task<GameLibrary>>? openInterim = null, ILogger? logger = null,
        InterimPolicy? policy = null)
    {
        this.logger = logger;
        this.policy = policy ?? new InterimPolicy();
        Opening = Task.Run(async () =>
        {
            var library = await open(Progress, stopping.Token);
            Publish(library, owned: false);
            return library;
        });
        if (openInterim is not null)
            publishing = Task.Run(() => PublishInterimAsync(openInterim));
    }

    /// <summary>Hosts a library that is already open.</summary>
    public LibraryHost(GameLibrary library)
    {
        Opening = Task.FromResult(library);
        Publish(library, owned: false);
    }

    /// <summary>
    /// Waits until a library can be served: the first interim one if there are any, else the one that is
    /// opened last. Returns false if there never will be one (the library could not be opened).
    /// </summary>
    public async Task<bool> WaitForServableAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.WhenAny(servable.Task, Opening).WaitAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
        }
        return servable.Task.IsCompletedSuccessfully;
    }

    /// <summary>
    /// Takes the newest library for as long as the lease is held, or returns null if there is none yet. A library
    /// that has since been replaced is released when its last lease is, not before, so what a Pi is being served is
    /// never taken from under it.
    /// </summary>
    public LibraryLease? Acquire()
    {
        lock (gate)
        {
            if (current is not { } entry || disposed)
                return null;
            entry.Leases++;
            return new LibraryLease(this, entry, generation);
        }
    }

    private bool Publish(GameLibrary library, bool owned)
    {
        Entry? replaced;
        lock (gate)
        {
            if (disposed || (owned && finalPublished))
            {
                if (owned)
                    library.Dispose();
                return false;
            }
            replaced = current;
            current = new Entry(library, owned);
            generation++;
            if (!owned)
                finalPublished = true;
        }
        servable.TrySetResult();
        if (replaced is not null)
            Retire(replaced);
        return true;
    }

    private void Retire(Entry entry)
    {
        bool release;
        lock (gate)
        {
            entry.Retired = true;
            release = entry.Leases == 0 && entry.Owned && !entry.Released;
            entry.Released |= release;
        }
        if (release)
            entry.Library.Dispose();
    }

    private void Release(Entry entry)
    {
        bool release;
        lock (gate)
        {
            entry.Leases--;
            release = entry.Leases == 0 && entry.Retired && entry.Owned && !entry.Released;
            entry.Released |= release;
        }
        if (release)
            entry.Library.Dispose();
    }

    private async Task PublishInterimAsync(Func<int, CancellationToken, Task<GameLibrary>> open)
    {
        int published = 0;
        var lastPublished = DateTime.MinValue;
        try
        {
            while (!Opening.IsCompleted && !stopping.IsCancellationRequested)
            {
                await Task.WhenAny(Opening, Task.Delay(policy.CheckInterval, stopping.Token));
                int done = Progress.CompletedPrefix;
                int total = Progress.Total;
                int growth = Math.Max(policy.MinIsos, total / 50);
                bool first = published == 0;
                if (Opening.IsCompleted || done >= total || done - published < (first ? policy.MinIsos : growth) ||
                    (!first && DateTime.UtcNow - lastPublished < policy.MinInterval))
                    continue;
                try
                {
                    var library = await open(done, stopping.Token);
                    if (!Publish(library, owned: true))
                        continue;
                    (published, lastPublished) = (done, DateTime.UtcNow);
                    logger?.LogInformation("Serving the {Games} ISO(s) indexed so far ({Done} of {Total}); indexing continues.",
                        library.Games.Count, done, total);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                    or ArgumentException)
                {
                    // Nothing exposable yet, or a file that changed: the next round tries again.
                    logger?.LogWarning("A library of the images done so far could not be opened; indexing continues: {Reason}", error.Message);
                    published = done;
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>Stops a scan still in progress and releases the library's files.</summary>
    public void Dispose()
    {
        stopping.Cancel();
        try
        {
            Opening.Wait();
        }
        catch (AggregateException)
        {
            // Cancelled or failed: there is no library to release.
        }
        try
        {
            publishing.Wait();
        }
        catch (AggregateException)
        {
        }
        Entry? last;
        lock (gate)
        {
            disposed = true;
            last = current;
        }
        if (last is not null)
            Retire(last);
        Library?.Dispose();
        stopping.Dispose();
    }

    internal sealed class Entry(GameLibrary library, bool owned)
    {
        public GameLibrary Library { get; } = library;
        /// <summary>Whether this host disposes the library when it is no longer needed. The final one is disposed by <see cref="Dispose"/>.</summary>
        public bool Owned { get; } = owned;
        public int Leases;
        public bool Retired;
        public bool Released;
    }

    /// <summary>A library held for serving. Dispose it when the Pi is done with it.</summary>
    public sealed class LibraryLease : IDisposable
    {
        private readonly LibraryHost host;
        private readonly Entry entry;
        private int released;

        internal LibraryLease(LibraryHost host, Entry entry, int generation)
        {
            this.host = host;
            this.entry = entry;
            Generation = generation;
        }

        public GameLibrary Library => entry.Library;

        /// <summary>Which publication this is; <see cref="LibraryHost.Generation"/> is higher once there is a newer one.</summary>
        public int Generation { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                host.Release(entry);
        }
    }
}
