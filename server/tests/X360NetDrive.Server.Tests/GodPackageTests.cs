using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Storage;
using static X360NetDrive.Server.Tests.GodPackageFixtures;

namespace X360NetDrive.Server.Tests;

public sealed class GodPackageTests
{
    private const int BlockSize = 0x1000;
    private const int BlocksPerGroup = 0xCC;
    private const int GroupsPerPart = 0xCB;
    private const int GroupBytes = BlocksPerGroup * BlockSize;
    /// <summary>The scan reads and hashes this many bytes (several groups) at a time.</summary>
    private const int BatchBytes = SvodHashIndex.GroupsPerBatch * GroupBytes;
    private const long PartBytes = (long)GroupsPerPart * GroupBytes;
    private const uint TitleId = 0x1234ABCD;
    private const uint MediaId = 0x55667788;
    private static readonly DateTimeOffset Modified =
        new(2021, 3, 4, 5, 6, 8, TimeSpan.Zero);
    private static readonly byte[] FirstPartTail = [0xFE, 0xED, 0xFA, 0xCE];
    private static readonly byte[] SecondPartHead = [0xDE, 0xAD, 0xBE, 0xEF];

    [Fact]
    public async Task CreateAsync_BuildsUnsignedHeaderHashIndexesAndData0001Mapping()
    {
        var source = CreatePartition(PartBytes + 0x2000, includeMarkers: true);
        using var temporary = new TemporaryDirectory();
        using var package = await CreateGodAsync(source, "Synthetic Title", TitleId, MediaId,
            temporary.Path, version: 0x01020304, baseVersion: 0xA0B0C0D0,
            discNumber: 2, discCount: 3, platform: 0x11, executableType: 0x22);

        Assert.False(package.IsSigned);
        Assert.Equal($"0000000000000000/{TitleId:X8}/00007000/{MediaId:X8}",
            package.PackageRelativePath);
        var contentType = Assert.IsType<VirtualDirectory>(
            package.ContentRoot.Find($"0000000000000000/{TitleId:X8}/00007000"));
        var headerFile = Assert.IsAssignableFrom<VirtualFile>(contentType.Find($"{MediaId:X8}"));
        var parts = Assert.IsType<VirtualDirectory>(contentType.Find($"{MediaId:X8}.data"));
        var data0 = Assert.IsAssignableFrom<VirtualFile>(parts.Find("Data0000"));
        var data1 = Assert.IsAssignableFrom<VirtualFile>(parts.Find("Data0001"));

        Assert.Equal(BlockSize + GroupsPerPart * BlockSize + PartBytes, data0.Length);
        Assert.Equal(2L * BlockSize + 0x2000, data1.Length);
        var header = await ReadAsync(headerFile, 0, checked((int)headerFile.Length));
        Assert.Equal("LIVE", Encoding.ASCII.GetString(header, 0, 4));
        Assert.All(header.AsSpan(4, 0x22C - 4).ToArray(), value => Assert.Equal((byte)0, value));
        Assert.Equal(Enumerable.Repeat((byte)0xFF, 8), header[0x22C..0x234]);
        Assert.All(header.AsSpan(0x234, 0x32C - 0x234).ToArray(), value => Assert.Equal((byte)0, value));
        Assert.Equal(MediaId, ReadBigEndianUInt32(header, 0x354));
        Assert.Equal(0x01020304u, ReadBigEndianUInt32(header, 0x358));
        Assert.Equal(0xA0B0C0D0u, ReadBigEndianUInt32(header, 0x35C));
        Assert.Equal(TitleId, ReadBigEndianUInt32(header, 0x360));
        Assert.Equal(new byte[] { 0x11, 0x22, 2, 3 }, header[0x364..0x368]);
        Assert.Equal(2u, ReadBigEndianUInt32(header, 0x39D));
        Assert.Equal((ulong)(data0.Length + data1.Length),
            BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(0x3A1, 8)));
        Assert.Equal(Encoding.BigEndianUnicode.GetBytes("Synthetic Title"),
            header.AsSpan(0x411, Encoding.BigEndianUnicode.GetByteCount("Synthetic Title")).ToArray());
        Assert.Equal(SHA1.HashData(header.AsSpan(0x344)), header[0x32C..0x340]);

        var master0 = await ReadAsync(data0, 0, BlockSize);
        var master1 = await ReadAsync(data1, 0, BlockSize);
        var groupTable1 = await ReadAsync(data1, BlockSize, BlockSize);
        Assert.Equal(SHA1.HashData(master0), header[0x37D..0x391]);
        Assert.Equal(SHA1.HashData(master1), master0[(GroupsPerPart * 20)..(GroupsPerPart * 20 + 20)]);
        Assert.Equal(SHA1.HashData(groupTable1), master1[..20]);
        Assert.Equal(SHA1.HashData(MakeExpectedBlock(SecondPartHead)), groupTable1[..20]);

        var firstPartTailOffset = PayloadOffset(PartBytes - FirstPartTail.Length);
        Assert.Equal(FirstPartTail, await ReadAsync(data0, firstPartTailOffset, FirstPartTail.Length));
        Assert.Equal(SecondPartHead, await ReadAsync(data1, 2 * BlockSize, SecondPartHead.Length));
        Assert.Equal(SecondPartHead, await ReadAsync(source, PartBytes, SecondPartHead.Length));

        var blockCount = (int)(header[0x392] << 16 | header[0x393] << 8 | header[0x394]);
        Assert.Equal((int)((source.Length + BlockSize - 1) / BlockSize), blockCount);
        Assert.Single(Directory.GetFiles(temporary.Path, "*.hashes"));
    }

    [Fact]
    public async Task CreateAsync_OriginalXboxUsesTitleIdPackageAndOriginalContentType()
    {
        var source = CreatePartition(0x12000);
        using var temporary = new TemporaryDirectory();
        using var package = await CreateGodAsync(source, "Original Title", TitleId, MediaId,
            temporary.Path, originalXbox: true);
        var expectedPath = $"0000000000000000/{TitleId:X8}/00005000/{TitleId:X8}";
        var headerFile = Assert.IsAssignableFrom<VirtualFile>(package.ContentRoot.Find(expectedPath));
        Assert.IsAssignableFrom<VirtualFile>(
            package.ContentRoot.Find(expectedPath + ".data/Data0000"));
        var header = await ReadAsync(headerFile, 0, 0xB000);

        Assert.Equal(expectedPath, package.PackageRelativePath);
        Assert.Equal(0x5000u, ReadBigEndianUInt32(header, 0x344));
        Assert.Equal(TitleId, ReadBigEndianUInt32(header, 0x360));
        Assert.Equal(new byte[] { 1, 1 }, header[0x366..0x368]);
        Assert.Equal(Enumerable.Repeat((byte)0xFF, 8), header[0x22C..0x234]);
        Assert.All(header.AsSpan(4, 0x22C - 4).ToArray(), value => Assert.Equal((byte)0, value));
        Assert.False(package.IsSigned);
    }

    [Fact]
    public async Task CreateAsync_DisposeDeletesOnlyItsOwnCacheAndKeepsSourceCallerOwned()
    {
        var source = CreatePartition(0x12000);
        using var temporary = new TemporaryDirectory();
        var callerFile = Path.Combine(temporary.Path, "caller-owned.txt");
        await File.WriteAllTextAsync(callerFile, "preserve");
        var first = await CreateGodAsync(source, "First", TitleId, MediaId, temporary.Path);
        var second = await CreateGodAsync(source, "Second", TitleId + 1, MediaId + 1, temporary.Path);
        try
        {
            Assert.Equal(2, Directory.GetFiles(temporary.Path, "*.hashes").Length);

            first.Dispose();

            Assert.Single(Directory.GetFiles(temporary.Path, "*.hashes"));
            Assert.Equal("MICR", Encoding.ASCII.GetString(await ReadAsync(source, 0x10000, 4)));
            Assert.Equal("preserve", await File.ReadAllTextAsync(callerFile));
            second.Dispose();
            Assert.Empty(Directory.GetFiles(temporary.Path, "*.hashes"));
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }
    }

    [Fact]
    public async Task CreateAsync_PositionalCancellationOverloadUsesDefaultMetadata()
    {
        var source = CreatePartition(0x12000);
        using var temporary = new TemporaryDirectory();
        using var package = await CreateGodAsync(source, "Defaults", TitleId, MediaId,
            temporary.Path, cancellationToken: CancellationToken.None);
        var header = Assert.IsAssignableFrom<VirtualFile>(
            package.ContentRoot.Find($"0000000000000000/{TitleId:X8}/00007000/{MediaId:X8}"));
        var bytes = await ReadAsync(header, 0x358, 16);

        Assert.Equal(new byte[4], bytes[..4]);
        Assert.Equal(new byte[4], bytes[4..8]);
        Assert.Equal(TitleId, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8, 4)));
        Assert.Equal(new byte[] { 0, 0, 1, 1 }, bytes[12..16]);
    }

    [Fact]
    public async Task CreateAsync_ReusesPersistentHashIndexForSameCacheKeyWithoutPayloadRescan()
    {
        var source = new CountingVirtualFile(CreatePartition(0x12000));
        using var temporary = new TemporaryDirectory();
        string firstIdentity;
        using (var first = await CreateGodAsync(source, "Cached", TitleId, MediaId,
                   temporary.Path, cacheKey: "auto-library:fixture-v1"))
        {
            firstIdentity = first.ContentIdentity;
            Assert.Single(Directory.GetFiles(temporary.Path, "*.hashes"));
        }

        source.Reads.Clear();
        var scan = new CountingVirtualFile(CreatePartition(0x12000));
        using var reused = await CreateGodAsync(source, "Cached", TitleId, MediaId,
            temporary.Path, cacheKey: "auto-library:fixture-v1", scanPartition: scan);

        Assert.Equal(firstIdentity, reused.ContentIdentity);
        Assert.Single(source.Reads);
        Assert.Equal((0x10000L, 0x800), source.Reads[0]);
        Assert.Empty(scan.Reads);
        Assert.Single(Directory.GetFiles(temporary.Path, "*.hashes"));
    }

    [Fact]
    public async Task CreateAsync_OpensDeferredScanForBuildButNotSavedIndex()
    {
        var source = CreatePartition(0x12000);
        var scan = new TrackingVirtualFile(CreatePartition(0x12000));
        using var temporary = new TemporaryDirectory();
        int opens = 0;
        var options = new SvodIndexOptions(temporary.Path)
        {
            CacheKey = "deferred",
            OpenScanPartition = () =>
            {
                opens++;
                return (scan, scan);
            }
        };
        var metadata = new GodMetadata("Deferred", TitleId, MediaId);

        using var built = await GodPackage.CreateAsync(source, metadata, options);
        using var saved = await GodPackage.CreateAsync(source, metadata, options);

        Assert.Equal(1, opens);
        Assert.Equal(IndexOrigin.Built, built.Build.Origin);
        Assert.Equal(IndexOrigin.Saved, saved.Build.Origin);
        Assert.Equal(built.ContentIdentity, saved.ContentIdentity);
        Assert.Equal(source.Length, scan.Reads.Sum(read => (long)read.Count));
        Assert.True(scan.IsDisposed);
    }

    [Fact]
    public async Task CreateAsync_PlaceholderDoesNotOpenDeferredScan()
    {
        using var temporary = new TemporaryDirectory();
        var options = new SvodIndexOptions(temporary.Path)
        {
            PlaceholderKey = "placeholder",
            OpenScanPartition = () => throw new InvalidOperationException("The scan must not open.")
        };

        using var package = await GodPackage.CreateAsync(
            CreatePartition(0x12000), new GodMetadata("Placeholder", TitleId, MediaId), options);

        Assert.Equal(IndexOrigin.Placeholder, package.Build.Origin);
        Assert.Empty(Directory.GetFiles(temporary.Path));
    }

    [Fact]
    public async Task CreateAsync_DoesNotOpenDeferredScanWhenIndexAppearsWhileWaitingForGate()
    {
        using var temporary = new TemporaryDirectory();
        using var gate = new SemaphoreSlim(1, 1);
        var observer = new QueuedObserver();
        var metadata = new GodMetadata("Shared", TitleId, MediaId);
        var options = new SvodIndexOptions(temporary.Path)
        {
            CacheKey = "deferred-shared",
            BuildGate = gate,
            Observer = observer,
            OpenScanPartition = () => throw new InvalidOperationException("The scan must not open.")
        };
        await gate.WaitAsync();
        var waiting = GodPackage.CreateAsync(CreatePartition(0x12000), metadata, options);
        string identity;
        try
        {
            await observer.QueuedTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(waiting.IsCompleted);
            using var built = await GodPackage.CreateAsync(CreatePartition(0x12000), metadata,
                new SvodIndexOptions(temporary.Path) { CacheKey = "deferred-shared" });
            identity = built.ContentIdentity;
        }
        finally
        {
            gate.Release();
        }

        using var saved = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(IndexOrigin.Saved, saved.Build.Origin);
        Assert.Equal(identity, saved.ContentIdentity);
    }

    [Fact]
    public async Task CreateAsync_CancelledDeferredScanIsDisposedAndReleasesGate()
    {
        using var temporary = new TemporaryDirectory();
        using var gate = new SemaphoreSlim(1, 1);
        using var cancellation = new CancellationTokenSource();
        var blocked = new BlockedReadVirtualFile(CreatePartition(0x12000));
        var scan = new TrackingVirtualFile(blocked);
        var options = new SvodIndexOptions(temporary.Path)
        {
            CacheKey = "deferred-cancelled",
            BuildGate = gate,
            OpenScanPartition = () => (scan, scan)
        };
        var creation = GodPackage.CreateAsync(CreatePartition(0x12000),
            new GodMetadata("Cancelled", TitleId, MediaId), options, cancellation.Token);

        try
        {
            await blocked.Started.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            cancellation.Cancel();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(scan.IsDisposed);
        Assert.Equal(1, gate.CurrentCount);
        Assert.Empty(Directory.GetFiles(temporary.Path));
    }

    [Fact]
    public async Task CreateAsync_DisposesDeferredScanWithMismatchedLength()
    {
        using var temporary = new TemporaryDirectory();
        var scan = new TrackingVirtualFile(CreatePartition(0x11800));
        var options = new SvodIndexOptions(temporary.Path) { OpenScanPartition = () => (scan, scan) };

        await Assert.ThrowsAsync<ArgumentException>(() => GodPackage.CreateAsync(
            CreatePartition(0x12000), new GodMetadata("Mismatch", TitleId, MediaId), options));

        Assert.True(scan.IsDisposed);
        Assert.Empty(scan.Reads);
        Assert.Empty(Directory.GetFiles(temporary.Path));
    }

    [Fact]
    public async Task CreateAsync_UsesScanForExactMultiGroupPartialTailHashesAndKeepsSourceBackedPayload()
    {
        var sourceBytes = CreatePatternedPartitionBytes(checked(2 * GroupBytes + 0x1800));
        var scanBytes = sourceBytes.ToArray();
        scanBytes[0x2000] ^= 0x5A;
        scanBytes[GroupBytes + 0x1000] ^= 0xA5;
        scanBytes[^1] ^= 0x3C;
        var source = new MemoryVirtualFile("source-partition.iso", sourceBytes, Modified);
        var scan = new TrackingVirtualFile(
            new MemoryVirtualFile("scan-partition.iso", scanBytes, Modified));
        using var temporary = new TemporaryDirectory();

        using var package = await CreateGodAsync(source, "Multi Group", TitleId, MediaId,
            temporary.Path, scanPartition: scan);

        Assert.False(scan.IsDisposed);
        // Every byte of the scan partition is read exactly once, in order; the chunking is an implementation detail.
        long nextOffset = 0;
        foreach (var (offset, length) in scan.Reads)
        {
            Assert.Equal(nextOffset, offset);
            nextOffset += length;
        }
        Assert.Equal(sourceBytes.Length, nextOffset);

        scan.Dispose();
        Assert.True(scan.IsDisposed);
        using var scanReference = await CreateGodAsync(
            new MemoryVirtualFile("scan-reference.iso", scanBytes, Modified),
            "Multi Group", TitleId, MediaId, temporary.Path);
        using var sourceReference = await CreateGodAsync(source, "Multi Group", TitleId, MediaId,
            temporary.Path);
        Assert.Equal(scanReference.ContentIdentity, package.ContentIdentity);
        Assert.NotEqual(sourceReference.ContentIdentity, package.ContentIdentity);

        var data = Assert.IsAssignableFrom<VirtualFile>(package.ContentRoot.Find(
            $"0000000000000000/{TitleId:X8}/00007000/{MediaId:X8}.data/Data0000"));
        var expected = BuildExpectedSvodPart(scanBytes, sourceBytes);
        Assert.Equal(expected, await ReadAsync(data, 0, expected.Length));
    }

    [Theory]
    [InlineData(2 * GroupBytes + 0x1800)] // within one scan batch
    [InlineData(BatchBytes + 0x1800)]     // crosses a batch boundary
    public async Task CreateAsync_HashesZeroPaddingLikeAnyOtherBlock(int length)
    {
        var bytes = CreatePatternedPartitionBytes(length);
        // Whole zero blocks straddling a group boundary, and a zero tail whose last block is only half
        // size: it must hash by its own length, not as the all-zero full block.
        Array.Clear(bytes, GroupBytes - 3 * BlockSize, 6 * BlockSize);
        Array.Clear(bytes, bytes.Length - 0x1800, 0x1800);
        var source = new MemoryVirtualFile("zero-padded.iso", bytes, Modified);
        using var temporary = new TemporaryDirectory();

        using var package = await CreateGodAsync(source, "Zero Padding", TitleId, MediaId, temporary.Path);

        var data = Assert.IsAssignableFrom<VirtualFile>(package.ContentRoot.Find(
            $"0000000000000000/{TitleId:X8}/00007000/{MediaId:X8}.data/Data0000"));
        var expected = BuildExpectedSvodPart(bytes, bytes);
        Assert.Equal(expected, await ReadAsync(data, 0, expected.Length));
    }

    [Fact]
    public async Task CreateAsync_ValidatesOriginalPartitionDescriptorInsteadOfScanDescriptor()
    {
        var source = new SparseVirtualFile("missing-descriptor.iso", 0x12000);
        var scan = new CountingVirtualFile(CreatePartition(0x12000));
        using var temporary = new TemporaryDirectory();

        await Assert.ThrowsAsync<InvalidDataException>(() => CreateGodAsync(
            source, "Invalid Original", TitleId, MediaId, temporary.Path, scanPartition: scan));

        Assert.Empty(scan.Reads);
        Assert.Empty(Directory.GetFiles(temporary.Path));
    }

    [Fact]
    public async Task CreateAsync_RejectsScanWithMismatchedLengthBeforeCreatingCache()
    {
        var source = CreatePartition(0x12000);
        var scan = new CountingVirtualFile(CreatePartition(0x11800));
        using var temporary = new TemporaryDirectory();

        await Assert.ThrowsAsync<ArgumentException>(() => CreateGodAsync(
            source, "Mismatched Scan", TitleId, MediaId, temporary.Path, scanPartition: scan));

        Assert.Empty(scan.Reads);
        Assert.Empty(Directory.GetFiles(temporary.Path));
    }

    [Fact]
    public async Task CreateAsync_StartsNextPartReadBeforeWritingCurrentGroupHashes()
    {
        var source = CreatePartition(PartBytes + 0x1800);
        using var temporary = new TemporaryDirectory();
        var scan = new ReadAheadObservingVirtualFile(
            CreatePartition(PartBytes + 0x1800), temporary.Path, PartBytes);
        var creation = CreateGodAsync(source, "Read Ahead", TitleId, MediaId,
            temporary.Path, scanPartition: scan);

        long lengthAtSecondGroupStart;
        try
        {
            lengthAtSecondGroupStart = await scan.SecondGroupStarted.WaitAsync(
                TimeSpan.FromSeconds(10));
        }
        finally
        {
            scan.ReleaseSecondGroupRead();
        }

        using var package = await creation;
        // The current group write would fill the configured GroupBytes cache buffer.
        Assert.InRange(lengthAtSecondGroupStart, 0, GroupBytes - 1);
        Assert.Equal(0, scan.ActiveReads);
    }

    [Fact]
    public async Task CreateAsync_ReadFailureDrainsScanReadAndRemovesUnpublishedCache()
    {
        var sourceBytes = CreatePatternedPartitionBytes(checked(BatchBytes + 0x1800)); // two batches: the second is read ahead
        var source = new MemoryVirtualFile("source-partition.iso", sourceBytes, Modified);
        using var temporary = new TemporaryDirectory();
        var scan = new FailingReadVirtualFile(
            new MemoryVirtualFile("scan-partition.iso", sourceBytes, Modified));
        var creation = CreateGodAsync(source, "Read Failure", TitleId, MediaId,
            temporary.Path, cacheKey: "read-failure", scanPartition: scan);

        await scan.FailingReadStarted.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.Equal(1, scan.ActiveReads);
        }
        finally
        {
            scan.FailRead();
        }

        await Assert.ThrowsAsync<IOException>(() => creation.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(0, scan.ActiveReads);
        Assert.Empty(Directory.GetFiles(temporary.Path));
    }

    [Fact]
    public async Task CreateAsync_CancellationDrainsScanReadAndRemovesUnpublishedCache()
    {
        var sourceBytes = CreatePatternedPartitionBytes(checked(BatchBytes + 0x1800)); // two batches: the second is read ahead
        var source = new MemoryVirtualFile("source-partition.iso", sourceBytes, Modified);
        using var temporary = new TemporaryDirectory();
        using var cancellation = new CancellationTokenSource();
        var scan = new CancellableReadVirtualFile(
            new MemoryVirtualFile("scan-partition.iso", sourceBytes, Modified));
        var creation = CreateGodAsync(source, "Read Cancellation", TitleId, MediaId,
            temporary.Path, cacheKey: "read-cancellation", scanPartition: scan,
            cancellationToken: cancellation.Token);

        await scan.BlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.Equal(1, scan.ActiveReads);
        }
        finally
        {
            cancellation.Cancel();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            creation.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(0, scan.ActiveReads);
        Assert.Empty(Directory.GetFiles(temporary.Path));
    }

    [Theory]
    [InlineData(0)]    // the master table
    [InlineData(4096)] // a group table
    [InlineData(-33)]  // the last hashed byte
    [InlineData(-1)]   // the checksum itself
    public async Task CreateAsync_VerifiesPersistentHashIndexChecksumOnFirstIndexRead(int corruptAt)
    {
        var source = CreatePartition(0x12000);
        using var temporary = new TemporaryDirectory();
        using (await CreateGodAsync(source, "Cached", TitleId, MediaId,
                   temporary.Path, cacheKey: "auto-library:corruptible"))
        {
        }

        var cache = Assert.Single(Directory.GetFiles(temporary.Path, "*.hashes"));
        var contents = await File.ReadAllBytesAsync(cache);
        contents[corruptAt < 0 ? contents.Length + corruptAt : corruptAt] ^= 0x80;
        await File.WriteAllBytesAsync(cache, contents);

        // Loading checks only the length, so starting with a large library does not read every index in full.
        using var package = await CreateGodAsync(source, "Cached", TitleId, MediaId,
            temporary.Path, cacheKey: "auto-library:corruptible");
        var header = Assert.IsAssignableFrom<VirtualFile>(package.ContentRoot.Find(
            $"0000000000000000/{TitleId:X8}/00007000/{MediaId:X8}"));
        Assert.Equal(16, (await ReadAsync(header, 0, 16)).Length); // not an index read

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(Part0(package), 0, 16));
        Assert.Contains("damaged", error.Message, StringComparison.OrdinalIgnoreCase);
        // The damage is remembered rather than retried, and the index is discarded so the next start rebuilds it.
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(Part0(package), 0, 16));
        Assert.Empty(Directory.GetFiles(temporary.Path, "*.hashes"));

        using var rebuilt = await CreateGodAsync(source, "Cached", TitleId, MediaId,
            temporary.Path, cacheKey: "auto-library:corruptible");
        Assert.Equal(16, (await ReadAsync(Part0(rebuilt), 0, 16)).Length);
    }

    [Fact]
    public async Task CreateAsync_RebuildsASavedHashIndexOfTheWrongLength()
    {
        var source = CreatePartition(0x12000);
        using var temporary = new TemporaryDirectory();
        byte[] whole;
        string cache;
        using (var first = await CreateGodAsync(source, "Cached", TitleId, MediaId, temporary.Path, cacheKey: "truncated"))
        {
            cache = first.IndexPath;
            whole = await File.ReadAllBytesAsync(cache);
        }
        await File.WriteAllBytesAsync(cache, whole[..^1]);

        using var package = await CreateGodAsync(source, "Cached", TitleId, MediaId, temporary.Path, cacheKey: "truncated");

        Assert.Equal(whole, await File.ReadAllBytesAsync(cache));
        Assert.Equal(16, (await ReadAsync(Part0(package), 0, 16)).Length);
        Assert.Equal(cache, Assert.Single(Directory.GetFiles(temporary.Path, "*.hashes")));
    }

    [Fact]
    public async Task CreateAsync_ServesSavedHashIndexToConcurrentFirstReaders()
    {
        var source = CreatePartition(0x12000);
        using var temporary = new TemporaryDirectory();
        byte[] expected;
        using (var first = await CreateGodAsync(source, "Cached", TitleId, MediaId,
                   temporary.Path, cacheKey: "auto-library:saved"))
            expected = await ReadAsync(Part0(first), 0, 3 * BlockSize);

        using var reused = await CreateGodAsync(source, "Cached", TitleId, MediaId,
            temporary.Path, cacheKey: "auto-library:saved");
        var reads = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ReadAsync(Part0(reused), 0, 3 * BlockSize)));

        Assert.All(reads, read => Assert.Equal(expected, read));
    }

    [Fact]
    public async Task CreateAsync_BuildGateLetsOnlyOneIndexScanRunAtATime()
    {
        using var temporary = new TemporaryDirectory();
        using var gate = new SemaphoreSlim(1, 1);
        var firstScan = new BlockedReadVirtualFile(CreatePartition(0x12000));
        var secondScan = new BlockedReadVirtualFile(CreatePartition(0x12000));
        var first = CreateGodAsync(CreatePartition(0x12000), "First", TitleId, MediaId,
            temporary.Path, scanPartition: firstScan, buildGate: gate);
        await firstScan.Started.WaitAsync(TimeSpan.FromSeconds(10));
        var second = CreateGodAsync(CreatePartition(0x12000), "Second", TitleId + 1, MediaId,
            temporary.Path, scanPartition: secondScan, buildGate: gate);

        // The second scan is queued behind the first; give it every chance to start early.
        await Task.Delay(200);
        Assert.False(secondScan.Started.IsCompleted);

        firstScan.Release();
        using var firstPackage = await first.WaitAsync(TimeSpan.FromSeconds(10));
        await secondScan.Started.WaitAsync(TimeSpan.FromSeconds(10));
        secondScan.Release();
        using var secondPackage = await second.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CreateAsync_PlaceholderKeyReadsNothingAndCreatesNoFile()
    {
        using var temporary = new TemporaryDirectory();
        var scan = new CountingReadVirtualFile(CreatePartition(0x12000));
        var options = new SvodIndexOptions(temporary.Path) { CacheKey = "k", ScanPartition = scan, PlaceholderKey = "image-1" };
        var metadata = new GodMetadata("Placeholder", TitleId, MediaId);

        using var first = await GodPackage.CreateAsync(CreatePartition(0x12000), metadata, options);
        using var again = await GodPackage.CreateAsync(CreatePartition(0x12000), metadata, options);
        using var other = await GodPackage.CreateAsync(CreatePartition(0x12000), metadata,
            options with { PlaceholderKey = "image-2" });

        Assert.Equal(0, scan.Reads);
        Assert.Empty(Directory.GetFiles(temporary.Path));
        Assert.Equal(IndexOrigin.Placeholder, first.Build.Origin);
        Assert.Equal(first.ContentIdentity, again.ContentIdentity);
        Assert.NotEqual(first.ContentIdentity, other.ContentIdentity);
    }

    [Fact]
    public async Task CreateAsync_PlaceholderKeyStillUsesASavedIndexAndReportsHowTheIndexWasObtained()
    {
        using var temporary = new TemporaryDirectory();
        var metadata = new GodMetadata("Saved", TitleId, MediaId);
        var built = await GodPackage.CreateAsync(CreatePartition(0x12000), metadata,
            new SvodIndexOptions(temporary.Path) { CacheKey = "k" });
        var saved = await GodPackage.CreateAsync(CreatePartition(0x12000), metadata,
            new SvodIndexOptions(temporary.Path) { CacheKey = "k", PlaceholderKey = "ignored" });
        using (built)
        using (saved)
        {
            Assert.Equal(IndexOrigin.Built, built.Build.Origin);
            Assert.Equal(0x12000, built.Build.BytesScanned);
            Assert.True(built.Build.Scan > TimeSpan.Zero);
            Assert.Equal(IndexOrigin.Saved, saved.Build.Origin);
            Assert.Equal(0, saved.Build.BytesScanned);
            Assert.Equal(built.ContentIdentity, saved.ContentIdentity);
            Assert.Equal(built.IndexPath, saved.IndexPath);
        }
    }

    [Fact]
    public async Task CreateAsync_WaitsOutABriefLockOnTheIndexAnotherImageJustSaved()
    {
        using var temporary = new TemporaryDirectory();
        var metadata = new GodMetadata("Shared", TitleId, MediaId);
        var options = new SvodIndexOptions(temporary.Path) { CacheKey = "k" };
        using (await GodPackage.CreateAsync(CreatePartition(0x12000), metadata, options))
        {
        }
        string saved = Assert.Single(Directory.GetFiles(temporary.Path, "svod-v1-*.hashes"));
        // The index is looked for before the build gate, so an identical image saved at that moment may still be held
        // for a little by a virus scanner or indexer, which refuses to share it.
        var held = new FileStream(saved, FileMode.Open, FileAccess.Read, FileShare.None);
        Task<GodPackage> loading;
        try
        {
            loading = GodPackage.CreateAsync(CreatePartition(0x12000), metadata, options);
            await Task.Delay(250);
            Assert.False(loading.IsFaulted);
        }
        finally
        {
            held.Dispose();
        }

        using var package = await loading.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(IndexOrigin.Saved, package.Build.Origin);
    }

    [Fact]
    public async Task CreateAsync_BuildsAgainWhenTheSavedIndexIsGone()
    {
        using var temporary = new TemporaryDirectory();
        var metadata = new GodMetadata("Gone", TitleId, MediaId);
        var options = new SvodIndexOptions(temporary.Path) { CacheKey = "k" };
        using (await GodPackage.CreateAsync(CreatePartition(0x12000), metadata, options))
        {
        }
        File.Delete(Assert.Single(Directory.GetFiles(temporary.Path, "svod-v1-*.hashes")));

        using var package = await GodPackage.CreateAsync(CreatePartition(0x12000), metadata, options);

        Assert.Equal(IndexOrigin.Built, package.Build.Origin);
    }

    [Fact]
    public async Task CreateAsync_UsesTheIndexAnotherServerSavedDuringTheScan()
    {
        using var temporary = new TemporaryDirectory();
        var slowScan = new BlockedReadVirtualFile(CreatePartition(0x12000));
        var slow = CreateGodAsync(CreatePartition(0x12000), "Shared", TitleId, MediaId,
            temporary.Path, cacheKey: "shared", scanPartition: slowScan);
        await slowScan.Started.WaitAsync(TimeSpan.FromSeconds(10));
        using var fast = await CreateGodAsync(CreatePartition(0x12000), "Shared", TitleId, MediaId,
            temporary.Path, cacheKey: "shared");

        slowScan.Release();
        using var late = await slow.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(fast.IndexPath, late.IndexPath);
        Assert.Equal([fast.IndexPath], Directory.GetFiles(temporary.Path));
        Assert.Equal(fast.ContentIdentity, late.ContentIdentity);
        Assert.Equal(await ReadAsync(FirstDataPart(fast), 0, 2 * BlockSize), await ReadAsync(FirstDataPart(late), 0, 2 * BlockSize));

        static VirtualFile FirstDataPart(GodPackage package) => Assert.IsAssignableFrom<VirtualFile>(
            package.ContentRoot.Find($"0000000000000000/{TitleId:X8}/00007000/{MediaId:X8}.data/Data0000"));
    }

    [Fact]
    public async Task CreateAsync_ReleasesBuildGateWhenTheScanIsCancelled()
    {
        using var temporary = new TemporaryDirectory();
        using var gate = new SemaphoreSlim(1, 1);
        using var cancellation = new CancellationTokenSource();
        var blocked = new BlockedReadVirtualFile(CreatePartition(0x12000));
        var cancelled = CreateGodAsync(CreatePartition(0x12000), "Cancelled", TitleId, MediaId,
            temporary.Path, scanPartition: blocked, buildGate: gate, cancellationToken: cancellation.Token);
        await blocked.Started.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(10)));

        using var next = await CreateGodAsync(CreatePartition(0x12000), "Next", TitleId, MediaId,
            temporary.Path, buildGate: gate).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CreateAsync_ContentIdentityTracksPayloadAndVersionButNotDisplayTitle()
    {
        var original = CreatePartition(0x12000);
        var changedPayload = CreatePartition(0x12000);
        changedPayload.Write(0x2000, [0x42]);
        using var temporary = new TemporaryDirectory();
        using var first = await CreateGodAsync(original, "First display title", TitleId, MediaId,
            temporary.Path, version: 7);
        using var renamed = await CreateGodAsync(original, "Different display title", TitleId, MediaId,
            temporary.Path, version: 7);
        using var changedPayloadPackage = await CreateGodAsync(changedPayload, "First display title",
            TitleId, MediaId, temporary.Path, version: 7);
        using var changedVersion = await CreateGodAsync(original, "First display title", TitleId,
            MediaId, temporary.Path, version: 8);

        Assert.Equal(first.ContentIdentity, renamed.ContentIdentity);
        Assert.NotEqual(first.ContentIdentity, changedPayloadPackage.ContentIdentity);
        Assert.NotEqual(first.ContentIdentity, changedVersion.ContentIdentity);
    }

    [Fact]
    public async Task CreateAsync_PreservesUnspecifiedDiscMetadataInHeader()
    {
        var source = CreatePartition(0x12000);
        using var temporary = new TemporaryDirectory();

        using var package = await CreateGodAsync(source, "Unspecified Disc", TitleId, MediaId,
            temporary.Path, discNumber: 0, discCount: 0);

        var headerFile = Assert.IsAssignableFrom<VirtualFile>(
            package.ContentRoot.Find(package.PackageRelativePath));
        var header = await ReadAsync(headerFile, 0x366, 2);
        Assert.Equal(new byte[] { 0, 0 }, header);
    }

    [Fact]
    public async Task CreateAsync_PreservesExactly63Utf16UnitsInHeaderFields()
    {
        const int displayTitleOffset = 0x411;
        const int displayTitleCopyOffset = 0x1691;
        string title = new('A', 63);
        var source = CreatePartition(0x12000);
        using var temporary = new TemporaryDirectory();

        using var package = await CreateGodAsync(source, title, TitleId, MediaId, temporary.Path);

        var headerFile = Assert.IsAssignableFrom<VirtualFile>(
            package.ContentRoot.Find(package.PackageRelativePath));
        var header = await ReadAsync(headerFile, 0, 0xB000);
        var expected = Encoding.BigEndianUnicode.GetBytes(title);
        Assert.Equal(expected, header.AsSpan(displayTitleOffset, expected.Length).ToArray());
        Assert.Equal(expected, header.AsSpan(displayTitleCopyOffset, expected.Length).ToArray());
        Assert.Equal(new byte[] { 0, 0 }, header.AsSpan(displayTitleOffset + expected.Length, 2).ToArray());
        Assert.Equal(new byte[] { 0, 0 }, header.AsSpan(displayTitleCopyOffset + expected.Length, 2).ToArray());
    }

    [Fact]
    public async Task CreateAsync_TruncatesAtSurrogateBoundaryInBothHeaderFields()
    {
        const int displayTitleOffset = 0x411;
        const int displayTitleCopyOffset = 0x1691;
        string title = new string('A', 62) + "😀";
        string expectedTitle = new('A', 62);
        var source = CreatePartition(0x12000);
        using var temporary = new TemporaryDirectory();

        using var package = await CreateGodAsync(source, title, TitleId, MediaId, temporary.Path);

        var headerFile = Assert.IsAssignableFrom<VirtualFile>(
            package.ContentRoot.Find(package.PackageRelativePath));
        var header = await ReadAsync(headerFile, 0, 0xB000);
        var expected = Encoding.BigEndianUnicode.GetBytes(expectedTitle);
        Assert.Equal(expected, header.AsSpan(displayTitleOffset, expected.Length).ToArray());
        Assert.Equal(expected, header.AsSpan(displayTitleCopyOffset, expected.Length).ToArray());
        Assert.Equal(new byte[] { 0, 0 }, header.AsSpan(displayTitleOffset + expected.Length, 2).ToArray());
        Assert.Equal(new byte[] { 0, 0 }, header.AsSpan(displayTitleCopyOffset + expected.Length, 2).ToArray());
    }

    [Theory]
    [InlineData((byte)0, (byte)1)]
    [InlineData((byte)1, (byte)0)]
    [InlineData((byte)2, (byte)1)]
    public async Task CreateAsync_RejectsInvalidDiscMetadata(byte discNumber, byte discCount)
    {
        var source = CreatePartition(0x12000);
        using var temporary = new TemporaryDirectory();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => CreateGodAsync(
            source, "Invalid Disc", TitleId, MediaId, temporary.Path,
            discNumber: discNumber, discCount: discCount));
        Assert.Empty(Directory.GetFiles(temporary.Path));
    }

    [Fact]
    public async Task CreateAsync_RejectsPartitionWithoutXdvdfsDescriptor()
    {
        var source = new SparseVirtualFile("missing-descriptor.iso", 0x12000);
        using var temporary = new TemporaryDirectory();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            CreateGodAsync(source, "Synthetic", TitleId, MediaId, temporary.Path));

        Assert.Contains("descriptor", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(temporary.Path));
    }

    internal static SparseVirtualFile CreatePartition(long length, bool includeMarkers = false)
    {
        var source = new SparseVirtualFile("synthetic-partition.iso", length);
        var descriptor = new byte[0x800];
        Encoding.ASCII.GetBytes("MICROSOFT*XBOX*MEDIA").CopyTo(descriptor, 0);
        Encoding.ASCII.GetBytes("MICROSOFT*XBOX*MEDIA").CopyTo(descriptor, 0x7EC);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(24), 1);
        source.Write(0x10000, descriptor);
        if (includeMarkers)
        {
            source.Write(PartBytes - FirstPartTail.Length, FirstPartTail);
            source.Write(PartBytes, SecondPartHead);
        }
        return source;
    }

    private static byte[] CreatePatternedPartitionBytes(int length)
    {
        var bytes = new byte[length];
        for (int index = 0; index < bytes.Length; index++)
            bytes[index] = (byte)(index * 31 + index / 7 + 0x5D);

        var descriptor = bytes.AsSpan(0x10000, 0x800);
        descriptor.Clear();
        Encoding.ASCII.GetBytes("MICROSOFT*XBOX*MEDIA").AsSpan().CopyTo(descriptor);
        Encoding.ASCII.GetBytes("MICROSOFT*XBOX*MEDIA").AsSpan().CopyTo(descriptor[0x7EC..]);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[20..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[24..], 1);
        return bytes;
    }

    private static byte[] BuildExpectedSvodPart(byte[] hashSource, byte[] payloadSource)
    {
        int groupCount = (hashSource.Length + GroupBytes - 1) / GroupBytes;
        var expected = new byte[BlockSize + groupCount * BlockSize + payloadSource.Length];
        var master = new byte[BlockSize];
        int sourceOffset = 0;
        for (int group = 0; group < groupCount; group++)
        {
            int count = Math.Min(GroupBytes, hashSource.Length - sourceOffset);
            var table = new byte[BlockSize];
            for (int blockOffset = 0, hashOffset = 0;
                 blockOffset < count;
                 blockOffset += BlockSize, hashOffset += 20)
            {
                int blockLength = Math.Min(BlockSize, count - blockOffset);
                SHA1.HashData(hashSource.AsSpan(sourceOffset + blockOffset, blockLength),
                    table.AsSpan(hashOffset, 20));
            }

            SHA1.HashData(table, master.AsSpan(group * 20, 20));
            int groupOffset = BlockSize + group * (BlockSize + GroupBytes);
            table.CopyTo(expected, groupOffset);
            payloadSource.AsSpan(sourceOffset, count)
                .CopyTo(expected.AsSpan(groupOffset + BlockSize, count));
            sourceOffset += count;
        }

        master.CopyTo(expected, 0);
        return expected;
    }

    private static long PayloadOffset(long sourceOffset)
    {
        var group = sourceOffset / GroupBytes;
        var withinGroup = sourceOffset % GroupBytes;
        return BlockSize + group * (BlockSize + GroupBytes) + BlockSize + withinGroup;
    }

    private static byte[] MakeExpectedBlock(byte[] prefix)
    {
        var block = new byte[BlockSize];
        prefix.CopyTo(block, 0);
        return block;
    }

    private static async Task<byte[]> ReadAsync(VirtualFile file, long offset, int count)
    {
        var result = new byte[count];
        var read = await file.ReadAsync(offset, result);
        Assert.Equal(count, read);
        return result;
    }

    private static uint ReadBigEndianUInt32(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));

    private sealed class CountingVirtualFile(VirtualFile inner)
        : VirtualFile(inner.Name, inner.LastModified)
    {
        public List<(long Offset, int Count)> Reads { get; } = [];
        public override long Length => inner.Length;

        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Reads.Add((offset, buffer.Length));
            return inner.ReadAsync(offset, buffer, cancellationToken);
        }
    }

    private sealed class TrackingVirtualFile(VirtualFile inner)
        : VirtualFile(inner.Name, inner.LastModified), IDisposable
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(long Offset, int Count)> reads = new();
        private int disposed;

        public IReadOnlyList<(long Offset, int Count)> Reads => reads.ToArray();
        public bool IsDisposed => Volatile.Read(ref disposed) != 0;
        public override long Length => inner.Length;

        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (IsDisposed)
                throw new ObjectDisposedException(nameof(TrackingVirtualFile));
            reads.Enqueue((offset, buffer.Length));
            return inner.ReadAsync(offset, buffer, cancellationToken);
        }

        public void Dispose() => Interlocked.Exchange(ref disposed, 1);
    }

    private sealed class QueuedObserver : IIndexBuildObserver
    {
        private readonly TaskCompletionSource queued = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task QueuedTask => queued.Task;
        public void Queued(long bytes) => queued.TrySetResult();
        public void Started() { }
        public void Scanned(long bytes) { }
        public void Ended(bool completed) { }
    }

    private sealed class ReadAheadObservingVirtualFile(
        VirtualFile inner, string cacheDirectory, long observedOffset)
        : VirtualFile(inner.Name, inner.LastModified)
    {
        private readonly TaskCompletionSource<long> secondGroupStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseSecondGroup =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int activeReads;

        public Task<long> SecondGroupStarted => secondGroupStarted.Task;
        public int ActiveReads => Volatile.Read(ref activeReads);
        public override long Length => inner.Length;

        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (offset != observedOffset)
                return inner.ReadAsync(offset, buffer, cancellationToken);

            Interlocked.Increment(ref activeReads);
            string? cachePath = Directory.GetFiles(cacheDirectory, "svod-*.hashes").SingleOrDefault();
            secondGroupStarted.TrySetResult(cachePath is null ? -1 : new FileInfo(cachePath).Length);
            return ReadSecondGroupAsync(offset, buffer, cancellationToken);
        }

        public void ReleaseSecondGroupRead() => releaseSecondGroup.TrySetResult();

        private async ValueTask<int> ReadSecondGroupAsync(long offset, Memory<byte> buffer,
            CancellationToken cancellationToken)
        {
            try
            {
                await releaseSecondGroup.Task.WaitAsync(cancellationToken);
                return await inner.ReadAsync(offset, buffer, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref activeReads);
            }
        }
    }

    private sealed class FailingReadVirtualFile(VirtualFile inner)
        : VirtualFile(inner.Name, inner.LastModified)
    {
        private readonly TaskCompletionSource failingReadStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource failRead =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int activeReads;

        public Task FailingReadStarted => failingReadStarted.Task;
        public int ActiveReads => Volatile.Read(ref activeReads);
        public override long Length => inner.Length;

        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (offset != BatchBytes)
                return inner.ReadAsync(offset, buffer, cancellationToken);

            Interlocked.Increment(ref activeReads);
            failingReadStarted.TrySetResult();
            return ThrowWhenReleasedAsync();
        }

        public void FailRead() => failRead.TrySetResult();

        private async ValueTask<int> ThrowWhenReleasedAsync()
        {
            try
            {
                await failRead.Task;
                throw new IOException("Synthetic scan read failure.");
            }
            finally
            {
                Interlocked.Decrement(ref activeReads);
            }
        }
    }

    private static VirtualFile Part0(GodPackage package) =>
        Assert.IsAssignableFrom<VirtualFile>(package.ContentRoot.Find(
            $"0000000000000000/{TitleId:X8}/00007000/{MediaId:X8}.data/Data0000"));

    /// <summary>Blocks every read until released, so a test can tell which scans have started.</summary>
    private sealed class BlockedReadVirtualFile(VirtualFile inner)
        : VirtualFile(inner.Name, inner.LastModified)
    {
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => started.Task;
        public override long Length => inner.Length;

        public void Release() => release.TrySetResult();

        public override async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return await inner.ReadAsync(offset, buffer, cancellationToken);
        }
    }

    /// <summary>Counts the reads made of it, so a test can show that none were.</summary>
    private sealed class CountingReadVirtualFile(VirtualFile inner)
        : VirtualFile(inner.Name, inner.LastModified)
    {
        private int reads;

        public int Reads => Volatile.Read(ref reads);
        public override long Length => inner.Length;

        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref reads);
            return inner.ReadAsync(offset, buffer, cancellationToken);
        }
    }

    private sealed class CancellableReadVirtualFile(VirtualFile inner)
        : VirtualFile(inner.Name, inner.LastModified)
    {
        private readonly TaskCompletionSource blockedReadStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int activeReads;

        public Task BlockedReadStarted => blockedReadStarted.Task;
        public int ActiveReads => Volatile.Read(ref activeReads);
        public override long Length => inner.Length;

        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (offset != BatchBytes)
                return inner.ReadAsync(offset, buffer, cancellationToken);

            Interlocked.Increment(ref activeReads);
            blockedReadStarted.TrySetResult();
            return WaitForCancellationAsync(cancellationToken);
        }

        private async ValueTask<int> WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }
            finally
            {
                Interlocked.Decrement(ref activeReads);
            }
        }
    }
}
