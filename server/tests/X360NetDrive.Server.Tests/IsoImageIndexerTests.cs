using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Library;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

public sealed class IsoImageIndexerTests
{
    [Fact]
    public async Task IndexAsync_AppliesResultsInPathOrderWhateverOrderTheyFinish()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var cache = Path.Combine(temp.Path, "cache");
        for (int index = 0; index < 11; index++)
            WriteIso(root, $"b{index:D2}.iso", (uint)(0x100 + index), (uint)(0x200 + index), 1, 1, (byte)(0x10 + index));
        // Warm the cache for the small ISOs, then add one that sorts first and must be hashed from scratch:
        // the others finish long before it does.
        await IndexAsync(root, cache, maxConcurrency: 1);
        WriteIso(root, "a-large.iso", 0x300, 0x400, 1, 1, 0x7F);
        await using (var large = new FileStream(Path.Combine(root, "a-large.iso"), FileMode.Append))
        {
            var chunk = new byte[1024 * 1024];
            Array.Fill(chunk, (byte)0xA5); // not zeros: all-zero blocks are not hashed, so they would be quick
            for (int megabyte = 0; megabyte < 31; megabyte++)
                await large.WriteAsync(chunk);
        }

        var concurrent = await IndexAsync(root, cache, maxConcurrency: 8);
        var sequential = await IndexAsync(root, cache, maxConcurrency: 1);

        Assert.Equal(12, concurrent.Sources.Length);
        Assert.Equal("a-large.iso", concurrent.Sources[0]);
        Assert.Equal(concurrent.Sources.Order(StringComparer.OrdinalIgnoreCase), concurrent.Sources);
        Assert.Equal(sequential.Sources, concurrent.Sources);
        Assert.Equal(sequential.Warnings, concurrent.Warnings);
        Assert.NotEmpty(concurrent.Warnings);
    }

    [Fact]
    public async Task IndexAsync_RunsUpToTheConfiguredNumberOfIsosAtOnce()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        for (int index = 0; index < 4; index++)
            WriteIso(root, $"game{index}.iso", (uint)(0x100 + index), (uint)(0x200 + index), 1, 1, (byte)index);
        // Each build waits at the barrier as it starts, so this only completes if all four overlap.
        using var barrier = new Barrier(4);
        var logger = new StartRendezvousLogger(barrier);
        var scan = new ScanContext(logger, new ScanProgress(), CancellationToken.None);
        var indexer = new IsoImageIndexer(scan, Path.Combine(temp.Path, "cache"), maxConcurrency: 4);

        try
        {
            await indexer.IndexAsync(Sources(root), titleName: null, recursive: true);

            Assert.Equal(4, scan.IsoItems.Count);
            Assert.Null(logger.Failure);
        }
        finally
        {
            Release(scan);
        }
    }

    [Fact]
    public async Task IndexAsync_CancellationReleasesEveryFileAndAppliesNothing()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        for (int index = 0; index < 12; index++)
            WriteIso(root, $"game{index:D2}.iso", (uint)(0x100 + index), (uint)(0x200 + index), 1, 1, (byte)index);
        using var cancellation = new CancellationTokenSource();
        var scan = new ScanContext(new CancelWhenIndexingStartsLogger(cancellation), new ScanProgress(), cancellation.Token);
        var indexer = new IsoImageIndexer(scan, Path.Combine(temp.Path, "cache"), maxConcurrency: 4);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            indexer.IndexAsync(Sources(root), titleName: null, recursive: true));

        Assert.Empty(scan.IsoItems);
        Assert.Empty(scan.Resources);
        AssertNoFileIsHeldOpen(root);
    }

    [Fact]
    public async Task IndexAsync_AFailureDrainsTheOtherBuildsAndReleasesTheirFiles()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        for (int index = 0; index < 6; index++)
            WriteIso(root, $"game{index}.iso", (uint)(0x100 + index), (uint)(0x200 + index), 1, 1, (byte)index);
        File.WriteAllBytes(Path.Combine(root, "game3-broken.iso"), new byte[128]);
        var scan = new ScanContext(NullLogger.Instance, new ScanProgress(), CancellationToken.None);
        var indexer = new IsoImageIndexer(scan, Path.Combine(temp.Path, "cache"), maxConcurrency: 4);

        // Outside a library scan (recursive: false) a bad ISO is an error, not an exclusion.
        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            indexer.IndexAsync(Sources(root), titleName: null, recursive: false));

        Assert.True(ContentTree.IsSkippable(error), error.ToString());
        Assert.Empty(scan.IsoItems);
        Assert.Empty(scan.Resources);
        AssertNoFileIsHeldOpen(root);
    }

    [Fact]
    public async Task IndexAsync_ExcludesBadIsosInOrderWhenScanningALibrary()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "a.iso", 0x101, 0x201, 1, 1, 1);
        File.WriteAllBytes(Path.Combine(root, "b-broken.iso"), new byte[128]);
        WriteIso(root, "c.iso", 0x103, 0x203, 1, 1, 3);
        File.WriteAllBytes(Path.Combine(root, "d-broken.iso"), new byte[128]);

        var result = await IndexAsync(root, Path.Combine(temp.Path, "cache"), maxConcurrency: 4);

        Assert.Equal(["a.iso", "c.iso"], result.Sources);
        Assert.Equal(["b-broken.iso", "d-broken.iso"], result.Excluded);
    }

    [Fact]
    public async Task IndexAsync_RejectsANonPositiveConcurrency()
    {
        var scan = new ScanContext(NullLogger.Instance, new ScanProgress(), CancellationToken.None);
        var indexer = new IsoImageIndexer(scan, "cache", maxConcurrency: 0);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            indexer.IndexAsync([], titleName: null, recursive: true));
    }

    [Fact]
    public async Task IndexAsync_HashesImagesOnDifferentDisksAtTheSameTime()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "disk-a/one.iso", 0x100, 0x200, 1, 1, 0x11);
        WriteIso(root, "disk-b/two.iso", 0x101, 0x201, 1, 1, 0x22);
        var progress = new ScanProgress();
        var scan = new ScanContext(NullLogger.Instance, progress, CancellationToken.None,
            new ScanTuning { DriveOf = path => path.Contains("disk-a") ? "A" : "B" });
        var indexer = new IsoImageIndexer(scan, Path.Combine(temp.Path, "cache"), maxConcurrency: 4);

        // Disk A is being read by something else (here, the test), as when another image on it is hashed.
        var diskA = scan.HashGates.For(Path.Combine(root, "disk-a", "one.iso"));
        await diskA.WaitAsync();
        var indexing = indexer.IndexAsync(Sources(root), titleName: null, recursive: true);
        try
        {
            // The image on the other disk does not wait for it.
            await EventuallyAsync(() => progress.Snapshot().Done == 1);
            var waiting = Assert.Single(progress.Snapshot().Active);
            Assert.Equal(("disk-a/one.iso", ScanActivityState.Queued), (waiting.Source, waiting.State));
            Assert.False(indexing.IsCompleted);
        }
        finally
        {
            diskA.Release();
        }

        await indexing.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, scan.IsoItems.Count);
        scan.Resources.ForEach(resource => resource.Dispose());
    }

    [Fact]
    public async Task IndexAsync_HashesImagesOnOneDiskOneAfterAnother()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "disk-a/one.iso", 0x100, 0x200, 1, 1, 0x11);
        WriteIso(root, "disk-a/two.iso", 0x101, 0x201, 1, 1, 0x22);
        var progress = new ScanProgress();
        var scan = new ScanContext(NullLogger.Instance, progress, CancellationToken.None, new ScanTuning { DriveOf = _ => "A" });
        var indexer = new IsoImageIndexer(scan, Path.Combine(temp.Path, "cache"), maxConcurrency: 4);

        var disk = scan.HashGates.For(Path.Combine(root, "disk-a", "one.iso"));
        await disk.WaitAsync();
        var indexing = indexer.IndexAsync(Sources(root), titleName: null, recursive: true);
        try
        {
            // Both wait their turn for the disk, however many images may be opened at once.
            await EventuallyAsync(() => progress.Snapshot().Active.Count(a => a.State == ScanActivityState.Queued) == 2);
            await Task.Delay(300);
            Assert.Equal(0, progress.Snapshot().Done);
            Assert.False(indexing.IsCompleted);
        }
        finally
        {
            disk.Release();
        }

        await indexing.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, scan.IsoItems.Count);
        scan.Resources.ForEach(resource => resource.Dispose());
    }

    private static IsoSource[] Sources(string root) =>
        Directory.GetFiles(root, "*.iso", SearchOption.AllDirectories)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(path => new IsoSource(path, Path.GetRelativePath(root, path).Replace('\\', '/')))
            .ToArray();

    private static async Task<IndexResult> IndexAsync(string root, string cache, int maxConcurrency)
    {
        var scan = new ScanContext(NullLogger.Instance, new ScanProgress(), CancellationToken.None);
        var indexer = new IsoImageIndexer(scan, cache, maxConcurrency);
        try
        {
            await indexer.IndexAsync(Sources(root), titleName: null, recursive: true);
            return new IndexResult(
                scan.IsoItems.Select(item => item.Source).ToArray(),
                scan.Warnings.Select(warning => $"{warning.Source}: {warning.Reason}").ToArray(),
                scan.Excluded.Select(excluded => excluded.Source).ToArray());
        }
        finally
        {
            Release(scan);
        }
    }

    private static void Release(ScanContext scan)
    {
        for (int index = scan.Resources.Count - 1; index >= 0; index--)
            scan.Resources[index].Dispose();
    }

    /// <summary>An open handle without delete sharing makes a Windows delete fail, which is how a leak shows up.</summary>
    private static void AssertNoFileIsHeldOpen(string root)
    {
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            File.Delete(file);
    }

    private sealed record IndexResult(string[] Sources, string[] Warnings, string[] Excluded);

    /// <summary>Every build blocks as it starts until all the others have started too.</summary>
    private sealed class StartRendezvousLogger(Barrier barrier) : ILogger
    {
        private Exception? failure;

        public Exception? Failure => failure;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Information || !formatter(state, exception).StartsWith("Indexing ISO", StringComparison.Ordinal))
                return;
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
            {
                failure = new TimeoutException("The ISOs were not indexed concurrently.");
                throw failure;
            }
        }
    }

    private sealed class CancelWhenIndexingStartsLogger(CancellationTokenSource cancellation) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Indexing ISO", StringComparison.Ordinal))
                cancellation.Cancel();
        }
    }
}
