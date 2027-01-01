using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Tests;

public sealed class SequentialScanFileTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("x360-seqscan-").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private string Write(long length, int seed = 7)
    {
        string path = Path.Combine(directory, $"image-{length}.bin");
        var random = new Random(seed);
        var data = new byte[length];
        random.NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static async Task<byte[]> ReadAsync(VirtualFile file, long offset, int length)
    {
        var buffer = new byte[length];
        int read = await file.ReadAsync(offset, buffer);
        return buffer[..read];
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(SequentialScanFile.ChunkBytes)]
    [InlineData(SequentialScanFile.ChunkBytes + 1)]
    [InlineData(2 * SequentialScanFile.ChunkBytes + 5)]
    public async Task Open_ReadsEveryByteOfAFileOfAnyLengthLikeAnOrdinaryFile(long length)
    {
        string path = Write(length);
        var expected = await File.ReadAllBytesAsync(path);
        using var file = SequentialScanFile.Open(path);

        Assert.Equal(length, file.Length);
        // Front to back in odd-sized pieces, as hashing does, and then the whole file in one read.
        var all = new List<byte>();
        for (long offset = 0; offset < length; offset += 1_000_003)
            all.AddRange(await ReadAsync(file, offset, 1_000_003));
        Assert.Equal(expected, all.ToArray());
        Assert.Equal(expected, await ReadAsync(file, 0, (int)length + 10));
    }

    [Fact]
    public async Task ReadAsync_MatchesAnOrdinaryFileForRandomAndUnalignedReadsAcrossChunks()
    {
        string path = Write(3 * SequentialScanFile.ChunkBytes + 12_345);
        using var scan = SequentialScanFile.Open(path);
        using var plain = new LocalVirtualFile(path);
        var random = new Random(11);

        for (int i = 0; i < 300; i++)
        {
            long offset = random.NextInt64(-0, plain.Length + 50);
            // Mostly short reads, now and then one longer than a chunk.
            int length = random.Next(0, 20) == 0 ? random.Next(SequentialScanFile.ChunkBytes, 2 * SequentialScanFile.ChunkBytes) : random.Next(0, 70_000);
            Assert.Equal(await ReadAsync(plain, offset, length), await ReadAsync(scan, offset, length));
        }
    }

    [Fact]
    public async Task ReadAsync_StopsAtTheEndOfTheFileAndRefusesNegativeOffsets()
    {
        string path = Write(10_000);
        using var file = SequentialScanFile.Open(path);

        Assert.Equal(0, await file.ReadAsync(10_000, new byte[10]));
        Assert.Equal(0, await file.ReadAsync(50_000, new byte[10]));
        Assert.Equal(0, await file.ReadAsync(0, Memory<byte>.Empty));
        Assert.Equal(4, (await ReadAsync(file, 9_996, 100)).Length);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await file.ReadAsync(-1, new byte[1]));
    }

    [Fact]
    public async Task ReadAsync_AnswersReadsFromSeveralThreadsAtOnce()
    {
        string path = Write(2 * SequentialScanFile.ChunkBytes + 77);
        var expected = await File.ReadAllBytesAsync(path);
        using var file = SequentialScanFile.Open(path);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            var random = new Random(worker);
            for (int i = 0; i < 100; i++)
            {
                long offset = random.NextInt64(0, expected.Length);
                int length = random.Next(1, 300_000);
                var got = await ReadAsync(file, offset, length);
                Assert.True(expected.AsSpan((int)offset, got.Length).SequenceEqual(got), $"worker {worker} read {length} at {offset}");
                Assert.Equal(Math.Min(length, expected.Length - offset), got.Length);
            }
        })));
    }

    [Fact]
    public async Task ReadAsync_CountsTheBytesItReadsFromTheDisk()
    {
        string path = Write(SequentialScanFile.ChunkBytes + 5_000);
        var before = SourceIo.Take();

        using (var file = SequentialScanFile.Open(path))
            for (long offset = 0; offset < file.Length; offset += 100_000)
                await ReadAsync(file, offset, 100_000);

        // Other tests run at the same time and are counted too: the totals are at least this test's own.
        var used = SourceIo.Take() - before;
        Assert.True(used.Opens >= 1);
        Assert.True(used.Reads >= 2);
        Assert.True(used.Bytes >= SequentialScanFile.ChunkBytes + 5_000);
    }

    [Fact]
    public void Open_BypassesTheFileCacheOnWindowsAndUsesItWhenAskedTo()
    {
        string path = Write(50_000);

        using (var file = SequentialScanFile.Open(path))
            Assert.Equal(OperatingSystem.IsWindows(), file.IsUnbuffered);
        using (var file = SequentialScanFile.Open(path, useFileCache: true))
            Assert.False(file.IsUnbuffered);
    }

    [Fact]
    public async Task Open_ReadsThroughTheFileCacheWhenAskedAndStillGivesTheSameBytes()
    {
        string path = Write(SequentialScanFile.ChunkBytes + 99);
        using var file = SequentialScanFile.Open(path, useFileCache: true);

        Assert.Equal(await File.ReadAllBytesAsync(path), await ReadAsync(file, 0, (int)file.Length));
    }

    [Fact]
    public void Open_SaysSoWhenTheFileIsMissing()
    {
        Assert.ThrowsAny<IOException>(() => SequentialScanFile.Open(Path.Combine(directory, "missing.iso")));
    }
}
