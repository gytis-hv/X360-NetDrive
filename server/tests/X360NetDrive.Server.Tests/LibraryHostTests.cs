using X360NetDrive.Server.Library;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

/// <summary>
/// The host that opens the library in the background and, for a first scan that takes hours, publishes libraries
/// of the images done so far: who may take a library, and when a replaced one is let go of.
/// </summary>
public sealed class LibraryHostTests
{
    private static readonly InterimPolicy Quick = new(TimeSpan.FromMilliseconds(10), TimeSpan.Zero, 5);

    private static async Task<GameLibrary> OpenAsync(TemporaryDirectory temp, string name)
    {
        var root = Path.Combine(temp.Path, name);
        WriteMixedLibraryFixtures(root);
        return await OpenMixedLibrary(root, Path.Combine(temp.Path, name + "-cache"));
    }

    /// <summary>A scan that goes on until the test lets it end, and a host publishing libraries of what it has done.</summary>
    private sealed class StagedScan : IDisposable
    {
        private readonly TaskCompletionSource<GameLibrary> finish = new();
        private readonly TaskCompletionSource<ScanProgress> began = new();
        private readonly List<int> requests = [];
        private int done;

        public StagedScan(Func<int, Task<GameLibrary>> interim, int total = 20, RecordingLogger? logger = null)
        {
            Host = new LibraryHost(async (progress, cancellation) =>
            {
                progress.Begin(total);
                began.SetResult(progress);
                return await finish.Task.WaitAsync(cancellation);
            }, async (count, _) =>
            {
                lock (requests)
                    requests.Add(count);
                return await interim(count);
            }, logger, Quick);
        }

        public LibraryHost Host { get; }

        public int[] Requests { get { lock (requests) return [.. requests]; } }

        /// <summary>Finishes <paramref name="count"/> more images, in order.</summary>
        public async Task FinishAsync(int count)
        {
            var progress = await began.Task;
            for (int index = 0; index < count; index++)
                progress.Enter($"{done}.iso", 0, done++).Dispose();
        }

        public void End(GameLibrary final) => finish.SetResult(final);

        public void Dispose() => Host.Dispose();
    }

    [Fact]
    public async Task Host_OfAnOpenLibraryServesItAtOnce()
    {
        using var temp = new TemporaryDirectory();
        using var library = await OpenAsync(temp, "a");
        using var host = new LibraryHost(library);

        Assert.True(await host.WaitForServableAsync(CancellationToken.None));
        Assert.Equal(1, host.Generation);
        Assert.Same(library, host.Newest);
        Assert.Same(library, host.Library);
        using var lease = host.Acquire();
        Assert.NotNull(lease);
        Assert.Same(library, lease.Library);
        Assert.Equal(1, lease.Generation);
    }

    [Fact]
    public async Task Host_HasNothingToTakeUntilTheScanEnds()
    {
        using var temp = new TemporaryDirectory();
        using var library = await OpenAsync(temp, "a");
        var ending = new TaskCompletionSource<GameLibrary>();
        using var host = new LibraryHost((_, cancellation) => ending.Task.WaitAsync(cancellation));

        Assert.Null(host.Acquire());
        Assert.Null(host.Newest);
        Assert.Null(host.Library);
        Assert.Equal(0, host.Generation);
        var waiting = host.WaitForServableAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);

        ending.SetResult(library);

        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(1, host.Generation);
        using var lease = host.Acquire();
        Assert.Same(library, lease?.Library);
    }

    [Fact]
    public async Task WaitForServable_IsFalseWhenTheLibraryCannotBeOpened()
    {
        using var host = new LibraryHost((_, _) => Task.FromException<GameLibrary>(new IOException("The drive is gone.")));

        Assert.False(await host.WaitForServableAsync(CancellationToken.None));
        Assert.Null(host.Acquire());
        Assert.Equal(0, host.Generation);
    }

    [Fact]
    public async Task WaitForServable_StopsWaitingWhenAskedTo()
    {
        var never = new TaskCompletionSource<GameLibrary>();
        using var host = new LibraryHost((_, cancellation) => never.Task.WaitAsync(cancellation));
        using var asked = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.WaitForServableAsync(asked.Token));
    }

    [Fact]
    public async Task Interim_PublishesTheImagesDoneSoFarAndThenTheWholeLibrary()
    {
        using var temp = new TemporaryDirectory();
        using var first = await OpenAsync(temp, "first");
        using var second = await OpenAsync(temp, "second");
        using var final = await OpenAsync(temp, "final");
        var interims = new Queue<GameLibrary>([first, second]);
        using var scan = new StagedScan(_ => Task.FromResult(interims.Dequeue()));
        var host = scan.Host;

        // Fewer than five images done is not worth a library of its own.
        await scan.FinishAsync(4);
        await Task.Delay(150);
        Assert.Equal(0, host.Generation);
        Assert.Empty(scan.Requests);

        await scan.FinishAsync(1);
        await EventuallyAsync(() => host.Generation == 1);
        Assert.Equal([5], scan.Requests);
        Assert.Same(first, host.Newest);
        using (var lease = host.Acquire())
            Assert.Same(first, lease?.Library);

        // A library of the next five, and not before.
        await scan.FinishAsync(4);
        await Task.Delay(150);
        Assert.Equal(1, host.Generation);
        await scan.FinishAsync(1);
        await EventuallyAsync(() => host.Generation == 2);
        Assert.Equal([5, 10], scan.Requests);
        Assert.Same(second, host.Newest);

        scan.End(final);
        await EventuallyAsync(() => host.Generation == 3);
        Assert.Same(final, host.Newest);
        Assert.Same(final, host.Library);
    }

    [Fact]
    public async Task Interim_ADoneScanPublishesNoInterimLibrary()
    {
        using var temp = new TemporaryDirectory();
        using var final = await OpenAsync(temp, "final");
        using var scan = new StagedScan(_ => throw new InvalidOperationException("Nothing is left to wait for."), total: 5);

        await scan.FinishAsync(5);
        await Task.Delay(150);

        Assert.Empty(scan.Requests);
        Assert.Equal(0, scan.Host.Generation);
        scan.End(final);
        await EventuallyAsync(() => scan.Host.Generation == 1);
    }

    [Fact]
    public async Task Interim_FinishingAfterFinalLibraryCannotReplaceIt()
    {
        using var temp = new TemporaryDirectory();
        using var interim = await OpenAsync(temp, "interim");
        using var final = await OpenAsync(temp, "final");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<GameLibrary>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scan = new StagedScan(_ =>
        {
            started.TrySetResult();
            return release.Task;
        });

        try
        {
            await scan.FinishAsync(5);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
            scan.End(final);
            await scan.Host.Opening.WaitAsync(TimeSpan.FromSeconds(20));
            release.TrySetResult(interim);
            await EventuallyAsync(() => !IsOpenAsync(interim).GetAwaiter().GetResult());

            Assert.Equal(1, scan.Host.Generation);
            Assert.Same(final, scan.Host.Newest);
            using var lease = scan.Host.Acquire();
            Assert.Same(final, lease?.Library);
        }
        finally
        {
            release.TrySetResult(interim);
        }
    }

    [Fact]
    public async Task Interim_LaterLibrariesNeedAtLeastTwoPercentMoreImages()
    {
        using var temp = new TemporaryDirectory();
        using var one = await OpenAsync(temp, "one");
        using var two = await OpenAsync(temp, "two");
        var interims = new Queue<GameLibrary>([one, two]);
        // 500 images: the second library waits for ten more, not five.
        using var scan = new StagedScan(_ => Task.FromResult(interims.Dequeue()), total: 500);

        await scan.FinishAsync(5);
        await EventuallyAsync(() => scan.Host.Generation == 1);
        await scan.FinishAsync(9);
        await Task.Delay(150);
        Assert.Equal(1, scan.Host.Generation);

        await scan.FinishAsync(1);
        await EventuallyAsync(() => scan.Host.Generation == 2);
        Assert.Equal([5, 15], scan.Requests);
    }

    [Fact]
    public async Task Interim_AReplacedLibraryIsLetGoOfOnlyOnceNoPiHoldsIt()
    {
        using var temp = new TemporaryDirectory();
        using var first = await OpenAsync(temp, "first");
        using var second = await OpenAsync(temp, "second");
        using var final = await OpenAsync(temp, "final");
        var interims = new Queue<GameLibrary>([first, second]);
        using var scan = new StagedScan(_ => Task.FromResult(interims.Dequeue()));
        var host = scan.Host;
        await scan.FinishAsync(5);
        await EventuallyAsync(() => host.Generation == 1);
        var held = host.Acquire();
        var alsoHeld = host.Acquire();
        Assert.NotNull(held);
        Assert.NotNull(alsoHeld);

        await scan.FinishAsync(5);
        await EventuallyAsync(() => host.Generation == 2);

        // A newer library exists, but a Pi still reading the older one is not cut off.
        Assert.True(await IsOpenAsync(first));
        Assert.Equal(1, held.Generation);
        Assert.NotEqual(host.Generation, held.Generation);
        held.Dispose();
        held.Dispose(); // Releasing twice releases once.
        Assert.True(await IsOpenAsync(first));
        alsoHeld.Dispose();
        Assert.False(await IsOpenAsync(first));
        // The one served now was not touched.
        Assert.True(await IsOpenAsync(second));

        // A library nobody holds is let go of when it is replaced.
        scan.End(final);
        await EventuallyAsync(() => host.Generation == 3);
        Assert.False(await IsOpenAsync(second));
        Assert.True(await IsOpenAsync(final));
    }

    [Fact]
    public async Task Interim_AFailedAttemptIsSkippedAndALaterOneMayWork()
    {
        using var temp = new TemporaryDirectory();
        using var library = await OpenAsync(temp, "library");
        var log = new RecordingLogger();
        int attempts = 0;
        using var scan = new StagedScan(_ => ++attempts == 1
            ? throw new IOException("Nothing to expose yet.")
            : Task.FromResult(library), logger: log);

        await scan.FinishAsync(5);
        await EventuallyAsync(() => attempts == 1);
        await Task.Delay(150);
        Assert.Equal(0, scan.Host.Generation);
        Assert.Contains("Nothing to expose yet.", Assert.Single(log.Warnings));

        // It is not retried at once: the next try waits for more images.
        Assert.Equal(1, attempts);
        await scan.FinishAsync(5);
        await EventuallyAsync(() => scan.Host.Generation == 1);
        Assert.Equal([5, 10], scan.Requests);
        Assert.Same(library, scan.Host.Newest);
    }

    [Fact]
    public async Task Dispose_ReleasesEveryLibraryOnceTheLastLeaseIsGone()
    {
        using var temp = new TemporaryDirectory();
        using var interim = await OpenAsync(temp, "interim");
        var scan = new StagedScan(_ => Task.FromResult(interim));
        await scan.FinishAsync(5);
        await EventuallyAsync(() => scan.Host.Generation == 1);
        var lease = scan.Host.Acquire();
        Assert.NotNull(lease);

        scan.Host.Dispose();

        // The Pi being served is the service's to hang up on; what it was reading stays until it lets go.
        Assert.Null(scan.Host.Acquire());
        Assert.True(await IsOpenAsync(interim));
        lease.Dispose();
        Assert.False(await IsOpenAsync(interim));
    }

    [Fact]
    public async Task Dispose_ReleasesTheFinalLibraryAndStopsAScanThatIsStillGoing()
    {
        using var temp = new TemporaryDirectory();
        using var final = await OpenAsync(temp, "final");
        var host = new LibraryHost(final);
        Assert.True(await IsOpenAsync(final));

        host.Dispose();

        Assert.False(await IsOpenAsync(final));
        Assert.Null(host.Acquire());

        // A scan in flight is told to stop, and disposing does not wait for it to finish.
        var cancelled = new TaskCompletionSource();
        var scanning = new LibraryHost(async (_, cancellation) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellation);
            }
            catch (OperationCanceledException)
            {
                cancelled.SetResult();
                throw;
            }
            return final;
        });
        scanning.Dispose();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
