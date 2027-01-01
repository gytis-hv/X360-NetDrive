using System.Buffers;
using System.Security.Cryptography;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.God;

/// <summary>
/// The on-disk SVOD hash index: per part, one master hash table followed by one hash table per group.
/// A persistent index carries a trailing SHA-256 of its contents.
/// </summary>
internal static class SvodHashIndex
{
    private const int ChecksumBytes = 32;

    /// <summary>Blocks hashed per parallel work item: large enough to amortise scheduling, small enough to spread a batch.</summary>
    private const int BlocksPerRun = 16;

    /// <summary>
    /// Groups hashed per parallel pass (about 6.5 MiB). One group is too little work to keep every core busy
    /// between the fork/join and the table write, so several are hashed together and their tables written at once.
    /// </summary>
    internal const int GroupsPerBatch = 8;

    /// <summary>SHA-1 of an all-zero block. Padding is common in disc images and need not be hashed.</summary>
    private static readonly byte[] ZeroBlockHash = SHA1.HashData(new byte[Svod.BlockSize]);

    /// <summary>A run of consecutive groups inside one part that is read, hashed and written together.</summary>
    private readonly record struct Batch(int Part, int FirstGroup, int Groups, long Offset, int Bytes, bool EndsPart);

    public static long PersistentLength(SvodGeometry geometry) => geometry.HashBytes + ChecksumBytes;

    /// <summary>
    /// Opens a saved persistent index: checks its length and returns the first master table's hash, which the
    /// package header needs. The checksum is not verified here; <see cref="VerifyChecksumAsync"/> does that when
    /// the index is first read, so starting with a large library does not read every index in full.
    /// </summary>
    public static async Task<byte[]> LoadAsync(string path, SvodGeometry geometry, CancellationToken cancellationToken)
    {
        await using var saved = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, Svod.BlockSize, FileOptions.Asynchronous | FileOptions.RandomAccess);
        if (saved.Length != PersistentLength(geometry))
            throw new InvalidDataException($"The saved GOD hash index has the wrong length: {path}.");
        var master = new byte[Svod.BlockSize];
        await saved.ReadExactlyAsync(master, cancellationToken);
        return SHA1.HashData(master);
    }

    /// <summary>Throws <see cref="InvalidDataException"/> unless the saved index still matches its trailing SHA-256.</summary>
    public static async Task VerifyChecksumAsync(string path, SvodGeometry geometry,
        CancellationToken cancellationToken = default)
    {
        await using var saved = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, Svod.BlockSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (saved.Length != PersistentLength(geometry))
            throw new InvalidDataException($"The saved GOD hash index has the wrong length: {path}.");
        byte[] digest = await HashAsync(saved, geometry.HashBytes, cancellationToken);
        byte[] expected = new byte[ChecksumBytes];
        await saved.ReadExactlyAsync(expected, cancellationToken);
        if (!CryptographicOperations.FixedTimeEquals(digest, expected))
            throw new InvalidDataException($"The saved GOD hash index is damaged: {path}.");
    }

    /// <summary>
    /// Scans the partition and writes the index to <paramref name="cachePath"/> (which must not exist).
    /// With <paramref name="appendChecksum"/> the file is made self-validating. Returns the first master hash.
    /// On failure the partial file is removed.
    /// </summary>
    public static async Task<byte[]> BuildAsync(VirtualFile scanSource, long partitionLength, SvodGeometry geometry,
        string cachePath, bool appendChecksum, CancellationToken cancellationToken, Action<long>? scanned = null)
    {
        bool created = false;
        try
        {
            byte[] firstMasterHash;
            await using (var cache = new FileStream(cachePath, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.Read, Svod.GroupBytes, FileOptions.Asynchronous | FileOptions.RandomAccess))
            {
                created = true;
                await WriteTablesAsync(cache, scanSource, partitionLength, geometry, scanned, cancellationToken);
                firstMasterHash = await LinkPartsAsync(cache, geometry, cancellationToken);
                if (appendChecksum)
                {
                    byte[] digest = await HashAsync(cache, geometry.HashBytes, cancellationToken);
                    await cache.WriteAsync(digest, cancellationToken);
                }
                await cache.FlushAsync(cancellationToken);
            }
            return firstMasterHash;
        }
        catch
        {
            if (created)
                TryDelete(cachePath);
            throw;
        }
    }

    public static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Hashes every group, writing group tables and each part's master table (read-ahead pipelined).</summary>
    private static async Task WriteTablesAsync(FileStream cache, VirtualFile scanSource, long partitionLength,
        SvodGeometry geometry, Action<long>? scanned, CancellationToken cancellationToken)
    {
        var batches = PlanBatches(partitionLength, geometry.PartCount);
        // Rented, not allocated: a library scans hundreds of images and these buffers are large-object-heap sized.
        int capacity = (int)Math.Min((long)GroupsPerBatch * Svod.GroupBytes, partitionLength);
        byte[] data = ArrayPool<byte>.Shared.Rent(capacity);
        byte[] nextData = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            await HashBatchesAsync(cache, scanSource, batches, geometry, data, nextData, scanned, cancellationToken);
        }
        finally
        {
            // Safe: every read into these buffers has completed or been drained before an exception leaves.
            ArrayPool<byte>.Shared.Return(data);
            ArrayPool<byte>.Shared.Return(nextData);
        }
    }

    private static async Task HashBatchesAsync(FileStream cache, VirtualFile scanSource, List<Batch> batches,
        SvodGeometry geometry, byte[] data, byte[] nextData, Action<long>? scanned, CancellationToken cancellationToken)
    {
        byte[] tables = new byte[GroupsPerBatch * Svod.BlockSize];
        byte[] master = new byte[Svod.BlockSize];
        await scanSource.ReadExactlyAsync(batches[0].Offset, data.AsMemory(0, batches[0].Bytes), cancellationToken);
        for (int i = 0; i < batches.Count; i++)
        {
            var batch = batches[i];
            if (batch.FirstGroup == 0)
            {
                Array.Clear(master);
                await cache.WriteAsync(master, cancellationToken); // placeholder, patched when the part ends
            }
            Task nextRead = i + 1 == batches.Count ? Task.CompletedTask :
                scanSource.ReadExactlyAsync(batches[i + 1].Offset, nextData.AsMemory(0, batches[i + 1].Bytes),
                    cancellationToken).AsTask();
            // Drain both operations before reusing buffers or cleaning up a failed cache.
            await Task.WhenAll(WriteBatchAsync(batch, data, tables, master, cache, cancellationToken), nextRead);
            scanned?.Invoke(batch.Bytes);
            (data, nextData) = (nextData, data);
            if (batch.EndsPart)
            {
                long nextPosition = cache.Position;
                cache.Position = geometry.PartOffsets[batch.Part];
                await cache.WriteAsync(master, cancellationToken);
                cache.Position = nextPosition;
            }
        }
    }

    private static List<Batch> PlanBatches(long partitionLength, int partCount)
    {
        var batches = new List<Batch>();
        for (int part = 0; part < partCount; part++)
        {
            long partStart = part * Svod.PartBytes;
            long partSize = Math.Min(Svod.PartBytes, partitionLength - partStart);
            int groups = (int)((partSize + Svod.GroupBytes - 1) / Svod.GroupBytes);
            for (int first = 0; first < groups; first += GroupsPerBatch)
            {
                int count = Math.Min(GroupsPerBatch, groups - first);
                long offset = partStart + (long)first * Svod.GroupBytes;
                int bytes = (int)Math.Min((long)count * Svod.GroupBytes, partStart + partSize - offset);
                batches.Add(new Batch(part, first, count, offset, bytes, EndsPart: first + count == groups));
            }
        }
        return batches;
    }

    /// <summary>Chains parts back to front: a full master has 203 hashes and its final slot links the next part.</summary>
    private static async Task<byte[]> LinkPartsAsync(FileStream cache, SvodGeometry geometry,
        CancellationToken cancellationToken)
    {
        byte[] table = new byte[Svod.BlockSize];
        byte[] nextHash = [];
        for (int part = geometry.PartCount - 1; part >= 0; part--)
        {
            cache.Position = geometry.PartOffsets[part];
            await cache.ReadExactlyAsync(table, cancellationToken);
            if (nextHash.Length != 0)
            {
                nextHash.CopyTo(table, Svod.GroupsPerPart * Svod.HashEntryBytes);
                cache.Position = geometry.PartOffsets[part];
                await cache.WriteAsync(table, cancellationToken);
            }
            nextHash = SHA1.HashData(table);
        }
        return nextHash;
    }

    /// <summary>Hashes a batch into one table per group, records each table's hash in the part's master, appends the tables.</summary>
    private static async Task WriteBatchAsync(Batch batch, byte[] data, byte[] tables, byte[] master,
        FileStream cache, CancellationToken cancellationToken)
    {
        HashBlocks(data.AsMemory(0, batch.Bytes), batch.Groups, tables);
        for (int group = 0; group < batch.Groups; group++)
            SHA1.HashData(tables.AsSpan(group * Svod.BlockSize, Svod.BlockSize),
                master.AsSpan((batch.FirstGroup + group) * Svod.HashEntryBytes, Svod.HashEntryBytes));
        await cache.WriteAsync(tables.AsMemory(0, batch.Groups * Svod.BlockSize), cancellationToken);
    }

    /// <summary>
    /// Writes one SHA-1 per 4 KiB block into the per-group tables (zero-padded). Hashing is the bottleneck of
    /// a scan (one core manages roughly 0.6 GB/s against several GB/s of file reads) and the blocks are
    /// independent, so the batch is split into runs that hash on separate cores.
    /// </summary>
    private static void HashBlocks(ReadOnlyMemory<byte> data, int groups, byte[] tables)
    {
        Array.Clear(tables, 0, groups * Svod.BlockSize);
        int runsPerGroup = (Svod.BlocksPerGroup + BlocksPerRun - 1) / BlocksPerRun;
        Parallel.For(0, groups * runsPerGroup, item =>
        {
            int group = item / runsPerGroup;
            int firstBlock = item % runsPerGroup * BlocksPerRun;
            int groupStart = group * Svod.GroupBytes;
            var groupData = data.Span.Slice(groupStart, Math.Min(Svod.GroupBytes, data.Length - groupStart));
            int blocks = (groupData.Length + Svod.BlockSize - 1) / Svod.BlockSize;
            HashRun(groupData, tables.AsSpan(group * Svod.BlockSize, Svod.BlockSize),
                firstBlock, Math.Min(blocks, firstBlock + BlocksPerRun));
        });
    }

    private static void HashRun(ReadOnlySpan<byte> data, Span<byte> table, int firstBlock, int endBlock)
    {
        for (int block = firstBlock; block < endBlock; block++)
        {
            var payload = data.Slice(block * Svod.BlockSize, Math.Min(Svod.BlockSize, data.Length - block * Svod.BlockSize));
            var entry = table.Slice(block * Svod.HashEntryBytes, Svod.HashEntryBytes);
            if (payload.Length == Svod.BlockSize && payload.IndexOfAnyExcept((byte)0) < 0)
                ZeroBlockHash.CopyTo(entry);
            else
                SHA1.HashData(payload, entry);
        }
    }

    private static async Task<byte[]> HashAsync(FileStream cache, long length, CancellationToken cancellation)
    {
        cache.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (length > 0)
            {
                int count = (int)Math.Min(length, buffer.Length);
                await cache.ReadExactlyAsync(buffer.AsMemory(0, count), cancellation);
                hash.AppendData(buffer.AsSpan(0, count));
                length -= count;
            }
            return hash.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
