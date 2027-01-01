using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Iso;

public sealed class IsoImage
{
    private const uint DiscSetKey = 0x000406ff;
    private const uint ExecutionInfoKey = 0x00040006;

    public required SliceVirtualFile Partition { get; init; }
    public required VirtualDirectory Root { get; init; }
    public required uint TitleId { get; init; }
    public required uint MediaId { get; init; }
    public required uint Version { get; init; }
    public required uint BaseVersion { get; init; }
    public required byte Platform { get; init; }
    public required byte ExecutableType { get; init; }
    public required byte DiscNumber { get; init; }
    public required byte DiscCount { get; init; }
    public required long PartitionOffset { get; init; }
    public bool IsOriginalXbox { get; init; }
    public string? DisplayTitle { get; init; }
    public string? TitleWarning { get; init; }
    public byte[]? Icon { get; init; }
    public uint? OriginalRegion { get; init; }
    public uint? OriginalRating { get; init; }
    public uint[] DiscMediaIds { get; init; } = [];
    public string? DiscSetWarning { get; init; }

    /// <summary>
    /// Identifies the image by content, wherever it is stored: SHA-256 over the volume descriptor and
    /// blocks sampled across the game partition.
    /// </summary>
    public required string Fingerprint { get; init; }

    internal const string PartitionName = "game-partition";

    /// <summary>The offsets at which a disc image may hold its XDVDFS game partition.</summary>
    internal static readonly long[] PartitionOffsets = [0, 0xFD90000, 0x2080000];

    public static async Task<IsoImage> OpenAsync(VirtualFile source, bool readTitle = true,
        CancellationToken cancellationToken = default)
    {
        var descriptor = new byte[2048];
        long? found = null;
        foreach (var offset in PartitionOffsets)
        {
            if (source.Length < offset + 0x10800)
                continue;
            await source.ReadExactlyAsync(offset + 0x10000, descriptor, cancellationToken);
            if (descriptor.AsSpan(0, 20).SequenceEqual("MICROSOFT*XBOX*MEDIA"u8))
            {
                found = offset;
                break;
            }
        }
        if (found is not long partitionOffset)
            throw new InvalidDataException("No XDVDFS descriptor was found at a supported Xbox ISO partition offset.");
        var partition = new SliceVirtualFile(PartitionName, source, partitionOffset, source.Length - partitionOffset);
        string fingerprint = await ComputeFingerprintAsync(partition, descriptor, cancellationToken);
        var root = await ReadRootAsync(partition, descriptor, cancellationToken);
        if (root.Find("default.xex") is not VirtualFile executable)
        {
            if (root.Find("default.xbe") is not VirtualFile xbe)
                throw new InvalidDataException("The ISO does not contain default.xex or default.xbe.");
            return await OpenOriginalAsync(partition, root, partitionOffset, xbe, fingerprint, cancellationToken);
        }
        var headers = await XexHeaders.ReadAsync(executable, "default.xex is not an Xbox 360 XEX2 executable.",
            "Invalid XEX2 optional-header table.", cancellationToken);
        var (discMediaIds, discSetWarning) = await ReadDiscSetAsync(executable, headers, cancellationToken);
        if (headers.Find(ExecutionInfoKey) is not uint infoOffset)
            throw new InvalidDataException("The XEX does not contain execution metadata.");
        if ((long)infoOffset + 24 > executable.Length)
            throw new InvalidDataException("XEX execution metadata lies outside the executable.");
        var info = new byte[24];
        await executable.ReadExactlyAsync(infoOffset, info, cancellationToken);
        uint titleId = BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(12));
        var title = readTitle ? await XexTitleReader.ReadAsync(executable, titleId, cancellationToken) : null;
        return new IsoImage
        {
            Partition = partition, Root = root, PartitionOffset = partitionOffset, Fingerprint = fingerprint,
            MediaId = BinaryPrimitives.ReadUInt32BigEndian(info),
            Version = BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(4)),
            BaseVersion = BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(8)),
            TitleId = titleId,
            Platform = info[16], ExecutableType = info[17],
            DiscNumber = info[18], DiscCount = info[19],
            DiscMediaIds = discMediaIds, DiscSetWarning = discSetWarning,
            DisplayTitle = title?.Title, TitleWarning = title?.Warning, Icon = title?.Icon
        };
    }

    private static Task<VirtualDirectory> ReadRootAsync(SliceVirtualFile partition, byte[] descriptor,
        CancellationToken cancellationToken) =>
        new DirectoryReader(partition, cancellationToken).ReadAsync("",
            BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(20)),
            BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(24)), 0);

    /// <summary>Reads the optional multi-disc media-ID list; malformed data is reported, not fatal.</summary>
    private static async Task<(uint[] MediaIds, string? Warning)> ReadDiscSetAsync(VirtualFile executable,
        XexHeaders headers, CancellationToken cancellationToken)
    {
        if (headers.Find(DiscSetKey) is not uint offset)
            return ([], null);
        if ((long)offset + 4 > executable.Length)
            return ([], "Disc-set metadata lies outside the executable.");
        var sizeBytes = new byte[4];
        await executable.ReadExactlyAsync(offset, sizeBytes, cancellationToken);
        uint size = BinaryPrimitives.ReadUInt32BigEndian(sizeBytes);
        if (size < 4 || (size - 4) % 16 != 0 || size > 4 + 16 * 64 || size > executable.Length - offset)
            return ([], "Invalid disc-set metadata.");
        var entries = new byte[checked((int)size - 4)];
        await executable.ReadExactlyAsync((long)offset + 4, entries, cancellationToken);
        return (Enumerable.Range(0, entries.Length / 16)
            .Select(i => BinaryPrimitives.ReadUInt32BigEndian(entries.AsSpan(i * 16 + 12))).ToArray(), null);
    }

    private static async Task<IsoImage> OpenOriginalAsync(SliceVirtualFile partition, VirtualDirectory root,
        long partitionOffset, VirtualFile executable, string fingerprint, CancellationToken cancellationToken)
    {
        const int headerLength = 0x11c;
        const int certificateLength = 92;
        if (executable.Length < headerLength)
            throw new InvalidDataException("default.xbe has a truncated header.");
        var header = new byte[headerLength];
        await executable.ReadExactlyAsync(0, header, cancellationToken);
        if (!header.AsSpan(0, 4).SequenceEqual("XBEH"u8))
            throw new InvalidDataException("default.xbe is not an original Xbox XBE executable.");
        uint imageBase = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x104));
        uint certificateAddress = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x118));
        long offset = (long)certificateAddress - imageBase;
        if (offset < 0 || offset > executable.Length - certificateLength)
            throw new InvalidDataException("XBE certificate lies outside the executable.");
        var certificate = new byte[certificateLength];
        await executable.ReadExactlyAsync(offset, certificate, cancellationToken);
        uint declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(certificate);
        if (declaredSize < certificateLength || declaredSize > executable.Length - offset)
            throw new InvalidDataException("XBE certificate is truncated.");
        uint? region = null;
        uint? rating = null;
        if (declaredSize >= 0xb0)
        {
            var extra = new byte[8];
            await executable.ReadExactlyAsync(offset + 0xa0, extra, cancellationToken);
            region = BinaryPrimitives.ReadUInt32LittleEndian(extra);
            rating = BinaryPrimitives.ReadUInt32LittleEndian(extra.AsSpan(4));
        }
        string title = Encoding.Unicode.GetString(certificate, 12, 80).Split('\0')[0].Trim();
        return new IsoImage
        {
            Partition = partition, Root = root, PartitionOffset = partitionOffset, Fingerprint = fingerprint,
            IsOriginalXbox = true,
            TitleId = BinaryPrimitives.ReadUInt32LittleEndian(certificate.AsSpan(8)),
            MediaId = 0, Version = 0, BaseVersion = 0, Platform = 0, ExecutableType = 0,
            DiscNumber = 0, DiscCount = 0,
            OriginalRegion = region, OriginalRating = rating,
            DisplayTitle = title.Length == 0 ? null : title,
            TitleWarning = title.Length == 0 ? "XBE certificate has no title." : null
        };
    }

    /// <summary>
    /// Small partitions are hashed whole; larger ones contribute evenly spaced blocks, which costs a handful
    /// of reads and still tells apart images that share a size and a volume descriptor.
    /// </summary>
    private static async Task<string> ComputeFingerprintAsync(VirtualFile partition, byte[] descriptor,
        CancellationToken cancellationToken)
    {
        const int sampleBytes = 4096;
        const int samples = 16;
        const int wholeLimit = 1024 * 1024;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(descriptor);
        if (partition.Length <= wholeLimit)
        {
            var all = new byte[(int)partition.Length];
            await partition.ReadExactlyAsync(0, all, cancellationToken);
            hash.AppendData(all);
        }
        else
        {
            var block = new byte[sampleBytes];
            long last = partition.Length - sampleBytes;
            for (int sample = 0; sample < samples; sample++)
            {
                await partition.ReadExactlyAsync(last / (samples - 1) * sample, block, cancellationToken);
                hash.AppendData(block);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed class DirectoryReader(VirtualFile partition, CancellationToken cancellationToken)
    {
        private readonly HashSet<(uint Sector, uint Size)> visited = [];
        private int entries;

        public async Task<VirtualDirectory> ReadAsync(string name, uint sector, uint size, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > 64 || size > 64 * 1024 * 1024)
                throw new InvalidDataException("Invalid, cyclic, or excessively large ISO directory.");
            var directory = new VirtualDirectory(name, partition.LastModified);
            if (size == 0)
                return directory;
            var offset = (long)sector * 2048;
            if (offset > partition.Length || size > partition.Length - offset)
                throw new InvalidDataException("ISO directory lies outside the game partition.");
            var table = new byte[checked((int)size)];
            await partition.ReadExactlyAsync(offset, table, cancellationToken);
            if (table.AsSpan().IndexOfAnyExcept((byte)0xFF) < 0)
                return directory;
            if (!visited.Add((sector, size)))
                throw new InvalidDataException("Cyclic ISO directory extent.");
            var stack = new Stack<int>();
            var seen = new HashSet<int>();
            stack.Push(0);
            while (stack.TryPop(out var at))
            {
                if (!seen.Add(at) || at < 0 || at > table.Length - 14 || ++entries > 1_000_000)
                    throw new InvalidDataException("Invalid XDVDFS directory tree.");
                var nameLength = table[at + 13];
                if (nameLength == 0 || nameLength > table.Length - at - 14)
                    throw new InvalidDataException("Invalid XDVDFS file name.");
                var childName = Encoding.Latin1.GetString(table, at + 14, nameLength);
                var childSector = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(at + 4));
                var childSize = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(at + 8));
                VirtualNode child = (table[at + 12] & 0x10) == 0
                    ? new SliceVirtualFile(childName, partition, (long)childSector * 2048, childSize)
                    : await ReadAsync(childName, childSector, childSize, depth + 1);
                directory.Add(child);
                var left = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(at));
                var right = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(at + 2));
                if (left != 0)
                    stack.Push(left * 4);
                if (right != 0)
                    stack.Push(right * 4);
            }
            return directory;
        }
    }
}
