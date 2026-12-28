using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.God;

/// <summary>
/// An unsigned SVOD content tree. It is not a Microsoft-signed or licensed
/// Games on Demand package and cannot be authenticated by a stock console.
/// The source and cache must remain unchanged and available while it is used.
/// </summary>
public sealed class GodPackage : IDisposable
{
    public const int MaxTitleCodeUnits = 63;
    private const int BlockSize = 0x1000;
    private const int BlocksPerGroup = 0xcc;
    private const int GroupsPerPart = 0xcb;
    private const int GroupBytes = BlocksPerGroup * BlockSize;
    private const long PartBytes = (long)GroupsPerPart * GroupBytes;
    private const int HeaderSize = 0xb000;
    private readonly string cachePath;
    private readonly bool keepCache;
    private readonly object disposalLock = new();
    private bool disposed;

    public VirtualDirectory ContentRoot { get; }
    public string PackageRelativePath { get; }
    public string ContentIdentity { get; }

    /// <summary>No signing or license generation is performed.</summary>
    public bool IsSigned => false;

    private GodPackage(VirtualDirectory contentRoot, string packageRelativePath, string cachePath,
        string contentIdentity, bool keepCache)
    {
        ContentRoot = contentRoot;
        PackageRelativePath = packageRelativePath;
        this.cachePath = cachePath;
        ContentIdentity = contentIdentity;
        this.keepCache = keepCache;
    }

    /// <summary>Removes ephemeral caches after reads stop; persistent caches and the caller-owned source remain.</summary>
    public void Dispose()
    {
        lock (disposalLock)
        {
            if (disposed)
                return;
            if (!keepCache)
                File.Delete(cachePath);
            disposed = true;
        }
    }

    public static Task<GodPackage> CreateAsync(
        VirtualFile isoPartition, string titleName, uint titleId, uint mediaId,
        string cacheDirectory, CancellationToken cancellationToken) =>
        CreateAsync(isoPartition, titleName, titleId, mediaId, cacheDirectory,
            version: 0, cancellationToken: cancellationToken);

    /// <summary>
    /// Builds the hash index by scanning the complete partition; payload bytes
    /// remain in the supplied virtual file. The cache directory must be outside
    /// the repository and have space for approximately one 4 KiB hash table
    /// per 0xcc payload blocks, plus one per data part.
    /// An optional caller-owned scan partition must contain the same bytes and
    /// is used only while building the index, never for subsequent payload reads.
    /// </summary>
    public static async Task<GodPackage> CreateAsync(
        VirtualFile isoPartition, string titleName, uint titleId, uint mediaId,
        string cacheDirectory, uint version = 0, uint baseVersion = 0,
        byte discNumber = 1, byte discCount = 1, byte platform = 0, byte executableType = 0,
        bool originalXbox = false, string? cacheKey = null, VirtualFile? scanPartition = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isoPartition);
        ArgumentException.ThrowIfNullOrWhiteSpace(titleName);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        if (titleName.Contains('\0'))
            throw new ArgumentException("Title cannot contain a null character.", nameof(titleName));
        if ((discNumber == 0) != (discCount == 0) || discNumber > discCount)
            throw new ArgumentOutOfRangeException(nameof(discNumber), "Invalid disc number or count.");
        string headerTitle = titleName;
        if (titleName.Length > MaxTitleCodeUnits)
        {
            int length = MaxTitleCodeUnits;
            if (char.IsHighSurrogate(titleName[length - 1]) && char.IsLowSurrogate(titleName[length]))
                length--;
            headerTitle = titleName[..length];
        }
        if (isoPartition.Length < 0x10800 || isoPartition.Length % 0x800 != 0)
            throw new InvalidDataException("The game partition must contain whole 2048-byte sectors.");
        if (scanPartition is not null && scanPartition.Length != isoPartition.Length)
            throw new ArgumentException("The scan partition must match the game partition length.", nameof(scanPartition));
        var scanSource = scanPartition ?? isoPartition;

        var descriptor = new byte[0x800];
        await isoPartition.ReadExactlyAsync(0x10000, descriptor, cancellationToken);
        if (!descriptor.AsSpan(0, 20).SequenceEqual("MICROSOFT*XBOX*MEDIA"u8) ||
            !descriptor.AsSpan(0x7ec, 20).SequenceEqual("MICROSOFT*XBOX*MEDIA"u8))
            throw new InvalidDataException("Missing XDVDFS volume descriptor at partition offset 0x10000.");
        long rootStart = (long)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(20)) * 0x800;
        long rootLength = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(24));
        if (rootLength == 0 || rootStart > isoPartition.Length || rootLength > isoPartition.Length - rootStart)
            throw new InvalidDataException("XDVDFS root directory is outside the partition.");

        var blocks = (isoPartition.Length + BlockSize - 1) / BlockSize;
        if (blocks > 0xffffff)
            throw new NotSupportedException("The SVOD block count exceeds its 24-bit field.");
        var partCount = checked((int)((isoPartition.Length + PartBytes - 1) / PartBytes));
        if (partCount > 10000)
            throw new NotSupportedException("More than 10000 SVOD data parts are not supported.");

        Directory.CreateDirectory(cacheDirectory);
        string? persistentPath = cacheKey is null ? null : Path.Combine(Path.GetFullPath(cacheDirectory),
            $"svod-v1-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey)))}.hashes");
        string cachePath = Path.Combine(Path.GetFullPath(cacheDirectory), $"svod-{Guid.NewGuid():N}.hashes");
        var partOffsets = new long[partCount];
        var partLengths = new long[partCount];
        long hashBytes = 0;
        long totalPartSize = 0;
        for (int part = 0; part < partCount; part++)
        {
            long partSize = Math.Min(PartBytes, isoPartition.Length - part * PartBytes);
            long groupCount = (partSize + GroupBytes - 1) / GroupBytes;
            partOffsets[part] = hashBytes;
            partLengths[part] = BlockSize + groupCount * BlockSize + partSize;
            hashBytes += BlockSize + groupCount * BlockSize;
            totalPartSize += partLengths[part];
        }
        if (persistentPath is not null && File.Exists(persistentPath))
        {
            await using var saved = new FileStream(persistentPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, BlockSize, FileOptions.Asynchronous | FileOptions.RandomAccess);
            if (saved.Length != hashBytes + 32)
                throw new InvalidDataException($"Invalid GOD hash cache length; remove this cache to rebuild: {persistentPath}");
            byte[] digest = await HashCacheAsync(saved, hashBytes, cancellationToken);
            byte[] expected = new byte[32];
            await saved.ReadExactlyAsync(expected, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(digest, expected))
                throw new InvalidDataException($"Invalid GOD hash cache checksum; remove this cache to rebuild: {persistentPath}");
            var master = new byte[BlockSize];
            saved.Position = 0;
            await saved.ReadExactlyAsync(master, cancellationToken);
            return CreatePackage(SHA1.HashData(master), persistentPath, true);
        }
        byte[] firstMasterHash;
        bool cacheCreated = false;
        try
        {
            await using (var cache = new FileStream(cachePath, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.Read, GroupBytes, FileOptions.Asynchronous | FileOptions.RandomAccess))
            {
                cacheCreated = true;
                byte[] data = new byte[GroupBytes];
                byte[] nextData = new byte[GroupBytes];
                byte[] table = new byte[BlockSize];
                long sourceOffset = 0;
                await scanSource.ReadExactlyAsync(0, data.AsMemory(0, (int)Math.Min(GroupBytes, isoPartition.Length)),
                    cancellationToken);
                for (int part = 0; part < partCount; part++)
                {
                    var partSize = Math.Min(PartBytes, isoPartition.Length - sourceOffset);
                    var groupCount = (int)((partSize + GroupBytes - 1) / GroupBytes);
                    byte[] master = new byte[BlockSize];
                    await cache.WriteAsync(master, cancellationToken);
                    long remaining = partSize;
                    for (int group = 0; group < groupCount; group++)
                    {
                        int count = (int)Math.Min(GroupBytes, remaining);
                        int nextCount = (int)Math.Min(GroupBytes, isoPartition.Length - sourceOffset - count);
                        Task nextRead = nextCount == 0 ? Task.CompletedTask :
                            scanSource.ReadExactlyAsync(sourceOffset + count, nextData.AsMemory(0, nextCount),
                                cancellationToken).AsTask();
                        // Drain both operations before reusing buffers or cleaning up a failed cache.
                        await Task.WhenAll(WriteGroupAsync(data.AsMemory(0, count), table,
                            master.AsMemory(group * 20, 20), cache, cancellationToken), nextRead);
                        (data, nextData) = (nextData, data);
                        sourceOffset += count;
                        remaining -= count;
                    }
                    long nextPosition = cache.Position;
                    cache.Position = partOffsets[part];
                    await cache.WriteAsync(master, cancellationToken);
                    cache.Position = nextPosition;
                }

                // A full master has 203 hashes; the final slot links the next part.
                byte[] nextHash = [];
                for (int part = partCount - 1; part >= 0; part--)
                {
                    cache.Position = partOffsets[part];
                    await cache.ReadExactlyAsync(table, cancellationToken);
                    if (nextHash.Length != 0)
                    {
                        nextHash.CopyTo(table, GroupsPerPart * 20);
                        cache.Position = partOffsets[part];
                        await cache.WriteAsync(table, cancellationToken);
                    }
                    nextHash = SHA1.HashData(table);
                }
                firstMasterHash = nextHash;
                if (persistentPath is not null)
                {
                    byte[] digest = await HashCacheAsync(cache, hashBytes, cancellationToken);
                    await cache.WriteAsync(digest, cancellationToken);
                }
                await cache.FlushAsync(cancellationToken);
            }
            if (persistentPath is not null)
                File.Move(cachePath, persistentPath);
            return CreatePackage(firstMasterHash, persistentPath ?? cachePath, persistentPath is not null);
        }
        catch
        {
            if (cacheCreated)
            {
                try { File.Delete(cachePath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw;
        }

        GodPackage CreatePackage(byte[] masterHash, string indexPath, bool persistent)
        {
            uint contentTypeId = originalXbox ? 0x5000u : 0x7000u;
            byte[] header = MakeHeader(headerTitle, titleId, mediaId, version, baseVersion,
                discNumber, discCount, platform, executableType, contentTypeId,
                (int)blocks, partCount, totalPartSize, masterHash);
            string title = titleId.ToString("X8");
            string package = (originalXbox ? titleId : mediaId).ToString("X8");
            string contentTypeName = contentTypeId.ToString("X8");
            string relativePath = $"0000000000000000/{title}/{contentTypeName}/{package}";
            var root = new VirtualDirectory("Content", isoPartition.LastModified);
            var allUsers = new VirtualDirectory("0000000000000000", isoPartition.LastModified);
            var titleDir = new VirtualDirectory(title, isoPartition.LastModified);
            var contentType = new VirtualDirectory(contentTypeName, isoPartition.LastModified);
            var partsDir = new VirtualDirectory(package + ".data", isoPartition.LastModified);
            root.Add(allUsers);
            allUsers.Add(titleDir);
            titleDir.Add(contentType);
            contentType.Add(new MemoryVirtualFile(package, header, isoPartition.LastModified));
            contentType.Add(partsDir);
            for (int part = 0; part < partCount; part++)
                partsDir.Add(new SvodPart($"Data{part:D4}", isoPartition, indexPath,
                    partOffsets[part], part * PartBytes, partLengths[part]));
            return new GodPackage(root, relativePath, indexPath, ComputeContentIdentity(header), persistent);
        }
    }

    private static async Task WriteGroupAsync(ReadOnlyMemory<byte> data, byte[] table,
        Memory<byte> masterHash, FileStream cache, CancellationToken cancellationToken)
    {
        Array.Clear(table);
        for (int offset = 0, hashOffset = 0; offset < data.Length; offset += BlockSize, hashOffset += 20)
            SHA1.HashData(data.Span.Slice(offset, Math.Min(BlockSize, data.Length - offset)),
                table.AsSpan(hashOffset, 20));
        SHA1.HashData(table, masterHash.Span);
        await cache.WriteAsync(table, cancellationToken);
    }

    internal static string ComputeContentIdentity(ReadOnlySpan<byte> header)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header.Slice(0x344, 4));
        hash.AppendData(header.Slice(0x354, 20));
        hash.AppendData(header.Slice(0x379, 0x24));
        hash.AppendData(header.Slice(0x39d, 12));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task<byte[]> HashCacheAsync(FileStream cache, long length, CancellationToken cancellation)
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

    private static byte[] MakeHeader(string title, uint titleId, uint mediaId, uint version,
        uint baseVersion, byte discNumber, byte discCount, byte platform, byte executableType,
        uint contentType, int blocks, int partCount,
        long totalPartSize, byte[] masterHash)
    {
        byte[] header = new byte[HeaderSize];
        "LIVE"u8.CopyTo(header);
        // ISO2GOD's unrestricted descriptor is metadata, not a Microsoft signature.
        header.AsSpan(0x22c, 8).Fill(0xff);
        Write32(0x340, 0xad0e);
        Write32(0x344, contentType);
        Write32(0x348, 2);
        Write32(0x354, mediaId);
        Write32(0x358, version);
        Write32(0x35c, baseVersion);
        Write32(0x360, titleId);
        header[0x364] = platform;
        header[0x365] = executableType;
        header[0x366] = discNumber;
        header[0x367] = discCount;
        header[0x379] = 0x24;
        header[0x37a] = 5;
        header[0x37b] = 5;
        header[0x37c] = 0x11;
        masterHash.CopyTo(header, 0x37d);
        header[0x392] = (byte)(blocks >> 16);
        header[0x393] = (byte)(blocks >> 8);
        header[0x394] = (byte)blocks;
        Write32(0x39d, (uint)partCount);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(0x3a1), (ulong)totalPartSize);
        Write32(0x3a9, 1);
        Encoding.BigEndianUnicode.GetBytes(title, header.AsSpan(0x411, 0x80));
        Encoding.BigEndianUnicode.GetBytes(title, header.AsSpan(0x1691, 0x80));
        SHA1.HashData(header.AsSpan(0x344, HeaderSize - 0x344), header.AsSpan(0x32c, 20));
        return header;

        void Write32(int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(offset), value);
    }

    private sealed class SvodPart(string name, VirtualFile source, string cachePath,
        long cacheOffset, long sourceStart, long length) : VirtualFile(name, source.LastModified)
    {
        public override long Length => length;

        public override async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            cancellationToken.ThrowIfCancellationRequested();
            if (offset >= Length || buffer.IsEmpty)
                return 0;
            int wanted = (int)Math.Min(buffer.Length, Length - offset);
            int done = 0;
            while (done < wanted)
            {
                long position = offset + done;
                long indexOffset;
                long payloadOffset;
                int count;
                if (position < BlockSize)
                {
                    indexOffset = cacheOffset + position;
                    payloadOffset = -1;
                    count = (int)Math.Min(wanted - done, BlockSize - position);
                }
                else
                {
                    long relative = position - BlockSize;
                    long group = relative / (BlockSize + GroupBytes);
                    int inGroup = (int)(relative % (BlockSize + GroupBytes));
                    if (inGroup < BlockSize)
                    {
                        indexOffset = cacheOffset + BlockSize + group * BlockSize + inGroup;
                        payloadOffset = -1;
                        count = Math.Min(wanted - done, BlockSize - inGroup);
                    }
                    else
                    {
                        indexOffset = -1;
                        payloadOffset = sourceStart + group * GroupBytes + inGroup - BlockSize;
                        count = Math.Min(wanted - done, BlockSize + GroupBytes - inGroup);
                    }
                }
                if (payloadOffset >= 0)
                    await source.ReadExactlyAsync(payloadOffset, buffer.Slice(done, count), cancellationToken);
                else
                {
                    using var handle = File.OpenHandle(cachePath, FileMode.Open, FileAccess.Read,
                        FileShare.Read, FileOptions.Asynchronous | FileOptions.RandomAccess);
                    int read = 0;
                    while (read < count)
                    {
                        int n = await RandomAccess.ReadAsync(handle, buffer.Slice(done + read, count - read),
                            indexOffset + read, cancellationToken);
                        if (n == 0)
                            throw new EndOfStreamException("SVOD hash cache was truncated.");
                        read += n;
                    }
                }
                done += count;
            }
            return done;
        }
    }
}
