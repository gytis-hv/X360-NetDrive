using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Library;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

/// <summary>What a scan reports about how far it has come: images, bytes, hashing rate and what is left.</summary>
public sealed class ScanProgressTests
{
    [Fact]
    public void Snapshot_CountsImagesAndBytesAsTheyFinish()
    {
        var progress = new ScanProgress();
        progress.Begin(2, 300);

        var first = progress.Enter("a.iso", 100);
        var second = progress.Enter("b.iso", 200);
        Assert.Equal(["a.iso", "b.iso"], progress.Snapshot().Active.Select(a => a.Source));
        first.Dispose();
        first.Dispose(); // Leaving twice counts once.

        var snapshot = progress.Snapshot();
        Assert.Equal((1, 2, 100L, 300L), (snapshot.Done, snapshot.Total, snapshot.DoneBytes, snapshot.TotalBytes));
        Assert.Equal(["b.iso"], snapshot.Active.Select(a => a.Source));
        second.Dispose();
        Assert.Empty(progress.Snapshot().Active);
        Assert.Equal(TimeSpan.Zero, progress.Snapshot().Eta);
    }

    [Fact]
    public void Snapshot_FollowsAnImageFromQueuedToHashing()
    {
        var progress = new ScanProgress();
        progress.Begin(1, 1000);
        using var iso = progress.Enter("a.iso", 1000);
        Assert.Equal(ScanActivityState.Opening, progress.Snapshot().Active.Single().State);

        iso.Queued(900);
        var queued = progress.Snapshot().Active.Single();
        Assert.Equal((ScanActivityState.Queued, 0L, 900L), (queued.State, queued.HashedBytes, queued.HashBytes));
        Assert.Null(progress.Snapshot().Eta);

        iso.Started();
        iso.Scanned(300);
        var hashing = progress.Snapshot();
        Assert.Equal((ScanActivityState.Hashing, 300L), (hashing.Active.Single().State, hashing.Active.Single().HashedBytes));
        Assert.Equal(300, hashing.HashedBytes);
        Assert.True(hashing.IsHashing);
    }

    [Fact]
    public void Snapshot_EstimatesWhatIsLeftFromHowOftenImagesNeededHashing()
    {
        var progress = new ScanProgress();
        progress.Begin(4, 4000);

        // One image was already indexed and needs nothing; the second needs all of its 1000 bytes hashed.
        progress.Enter("cached.iso", 1000).Dispose();
        using var building = progress.Enter("new.iso", 1000);
        building.Queued(1000);
        building.Started();
        Thread.Sleep(120);
        building.Scanned(250);

        var snapshot = progress.Snapshot();
        // Half the bytes reached needed hashing, so half of the 2000 not yet reached are expected to: 1000 + 1000.
        Assert.Equal(2000, snapshot.HashBytesExpected);
        Assert.True(snapshot.HashBytesPerSecond > 0);
        Assert.True(snapshot.Eta > TimeSpan.Zero);
        // 1750 bytes remain at the measured rate, whatever that was.
        Assert.Equal(1750 / snapshot.HashBytesPerSecond!.Value, snapshot.Eta!.Value.TotalSeconds, precision: 3);
    }

    [Fact]
    public void Snapshot_TakesBackABuildThatDidNotHappen()
    {
        var progress = new ScanProgress();
        progress.Begin(1, 1000);
        using var iso = progress.Enter("a.iso", 1000);
        iso.Queued(1000);
        iso.Started();
        iso.Scanned(400);

        // Another source saved the same index first, or the build failed.
        iso.Ended(completed: false);

        var snapshot = progress.Snapshot();
        Assert.Equal(0, snapshot.HashedBytes);
        Assert.Equal(0, snapshot.HashBytesExpected);
        Assert.Null(snapshot.Eta);
    }

    [Fact]
    public void Snapshot_KeepsWhatACompletedBuildHashed()
    {
        var progress = new ScanProgress();
        progress.Begin(1, 1000);
        using (var iso = progress.Enter("a.iso", 1000))
        {
            iso.Queued(1000);
            iso.Started();
            iso.Scanned(1000);
            iso.Ended(completed: true);
        }

        var snapshot = progress.Snapshot();
        Assert.Equal((1000L, 1000L, 1000L), (snapshot.HashedBytes, snapshot.HashBytesExpected, snapshot.DoneBytes));
    }

    [Fact]
    public void Snapshot_LeavingAnImageEndsItsBuild()
    {
        var progress = new ScanProgress();
        progress.Begin(1, 1000);
        var iso = progress.Enter("a.iso", 1000);
        iso.Queued(1000);
        iso.Started();
        iso.Scanned(100);

        iso.Dispose(); // Cancelled mid-scan.

        Assert.Equal(0, progress.Snapshot().HashedBytes);
        Assert.Empty(progress.Snapshot().Active);
    }

    [Fact]
    public async Task OpenAsync_ReportsEveryByteHashedAndNoneWhenTheIndexesAreSaved()
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        WriteIso(root, "a.iso", 1, 2, 1, 1, 0x31);
        WriteIso(root, "sub/b.iso", 3, 4, 1, 1, 0x32);
        string cache = Path.Combine(temp.Path, "cache");

        var first = new ScanProgress();
        using (await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, progress: first))
        {
        }
        var built = first.Snapshot();
        Assert.Equal((2, 2), (built.Done, built.Total));
        Assert.True(built.TotalBytes > 0);
        Assert.Equal(built.TotalBytes, built.DoneBytes);
        Assert.InRange(built.HashedBytes, 1, built.TotalBytes);
        Assert.Empty(built.Active);

        var second = new ScanProgress();
        using (await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, progress: second))
        {
        }
        var saved = second.Snapshot();
        Assert.Equal(0, saved.HashedBytes);
        Assert.Equal(built.TotalBytes, saved.DoneBytes);
    }

    [Fact]
    public void CompletedPrefix_IsTheUnbrokenRunOfFinishedImages()
    {
        var progress = new ScanProgress();
        progress.Begin(5);
        Assert.Equal(0, progress.CompletedPrefix);

        // Images finish out of order (eight are indexed at once): only the run from the start counts,
        // because the library built from it is made of images that are all done.
        var third = progress.Enter("c.iso", 0, ordinal: 2);
        var first = progress.Enter("a.iso", 0, ordinal: 0);
        var second = progress.Enter("b.iso", 0, ordinal: 1);
        third.Dispose();
        Assert.Equal(0, progress.CompletedPrefix);
        first.Dispose();
        Assert.Equal(1, progress.CompletedPrefix);
        second.Dispose();
        Assert.Equal(3, progress.CompletedPrefix);
        Assert.Equal(3, progress.Snapshot().Done);
    }

    [Fact]
    public void CompletedPrefix_IgnoresImagesThatAreNotPartOfTheList()
    {
        var progress = new ScanProgress();
        progress.Begin(2);

        progress.Enter("loose.iso", 0).Dispose();
        progress.Enter("elsewhere.iso", 0, ordinal: 7).Dispose();
        Assert.Equal(0, progress.CompletedPrefix);

        var iso = progress.Enter("a.iso", 0, ordinal: 0);
        iso.Dispose();
        iso.Dispose(); // Leaving twice counts once.
        Assert.Equal(1, progress.CompletedPrefix);
    }

    [Fact]
    public void CompletedPrefix_StartsOverWithTheNextScan()
    {
        var progress = new ScanProgress();
        progress.Begin(2);
        progress.Enter("a.iso", 0, ordinal: 0).Dispose();
        progress.Enter("b.iso", 0, ordinal: 1).Dispose();
        Assert.Equal(2, progress.CompletedPrefix);

        progress.Begin(3);

        Assert.Equal(0, progress.CompletedPrefix);
    }

    [Fact]
    public void Text_WritesSizesAndTimesForPeople()
    {
        Assert.Equal("0 B", ScanText.Bytes(0));
        Assert.Equal("1.5 KB", ScanText.Bytes(1536));
        Assert.Equal("812 MB", ScanText.Bytes(812L * 1048576));
        Assert.Equal("3.5 TB", ScanText.Bytes((long)(3.5 * 1099511627776)));
        Assert.Equal("250 ms", ScanText.Duration(TimeSpan.FromMilliseconds(250)));
        Assert.Equal("45 s", ScanText.Duration(TimeSpan.FromSeconds(45)));
        Assert.Equal("12 min 5 s", ScanText.Duration(TimeSpan.FromSeconds(725)));
        Assert.Equal("9 h 20 min", ScanText.Duration(TimeSpan.FromMinutes(560)));
        Assert.Equal("2 d 3 h", ScanText.Duration(TimeSpan.FromHours(51)));
    }

    [Fact]
    public void Text_DescribesProgressInOneLine()
    {
        var snapshot = new ScanProgressSnapshot(12, 500, 120L << 30, 3584L << 30, 10L << 30, 3000L << 30,
            63.0 * 1048576, TimeSpan.FromHours(14), TimeSpan.FromMinutes(3), []);

        Assert.Equal("12 of 500 ISO images, 120 GB of 3.5 TB, reading new images at 63.0 MB/s, about 14 h 0 min left",
            ScanText.Describe(snapshot));
    }
}
