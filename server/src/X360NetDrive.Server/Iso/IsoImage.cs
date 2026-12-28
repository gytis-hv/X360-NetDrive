using System.Buffers.Binary;
using System.Text;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Iso;

public sealed class IsoImage
{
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

    public static async Task<IsoImage> OpenAsync(VirtualFile source, CancellationToken cancellationToken = default,
        bool readTitle = true)
    {
        var descriptor = new byte[2048];
        long? found = null;
        foreach (var offset in new long[] { 0, 0xFD90000, 0x2080000 })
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
        var partition = new SliceVirtualFile("game-partition", source, partitionOffset, source.Length - partitionOffset);
        var reader = new DirectoryReader(partition, cancellationToken);
        var root = await reader.ReadAsync("", BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(20)),
            BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(24)), 0);
        if (root.Find("default.xex") is not VirtualFile executable)
        {
            if (root.Find("default.xbe") is not VirtualFile xbe)
                throw new InvalidDataException("The ISO does not contain default.xex or default.xbe.");
            return await OpenOriginalAsync(partition, root, partitionOffset, xbe, cancellationToken);
        }
        var prefix = new byte[24];
        await executable.ReadExactlyAsync(0, prefix, cancellationToken);
        if (!prefix.AsSpan(0, 4).SequenceEqual("XEX2"u8))
            throw new InvalidDataException("default.xex is not an Xbox 360 XEX2 executable.");
        var count = BinaryPrimitives.ReadUInt32BigEndian(prefix.AsSpan(20));
        if (count > 4096 || 24L + count * 8L > executable.Length)
            throw new InvalidDataException("Invalid XEX2 optional-header table.");
        var headers = new byte[checked((int)count * 8)];
        await executable.ReadExactlyAsync(24, headers, cancellationToken);
        uint[] discMediaIds = [];
        string? discSetWarning = null;
        for (var index = 0; index < count; index++)
        {
            var at = checked((int)index * 8);
            if (BinaryPrimitives.ReadUInt32BigEndian(headers.AsSpan(at)) != 0x000406ff)
                continue;
            var offset = BinaryPrimitives.ReadUInt32BigEndian(headers.AsSpan(at + 4));
            if ((long)offset + 4 > executable.Length)
            {
                discSetWarning = "Disc-set metadata lies outside the executable.";
                break;
            }
            var sizeBytes = new byte[4];
            await executable.ReadExactlyAsync(offset, sizeBytes, cancellationToken);
            uint size = BinaryPrimitives.ReadUInt32BigEndian(sizeBytes);
            if (size < 4 || (size - 4) % 16 != 0 || size > 4 + 16 * 64 || size > executable.Length - offset)
            {
                discSetWarning = "Invalid disc-set metadata.";
                break;
            }
            var entries = new byte[checked((int)size - 4)];
            await executable.ReadExactlyAsync((long)offset + 4, entries, cancellationToken);
            discMediaIds = Enumerable.Range(0, entries.Length / 16)
                .Select(i => BinaryPrimitives.ReadUInt32BigEndian(entries.AsSpan(i * 16 + 12))).ToArray();
            break;
        }
        for (var index = 0; index < count; index++)
        {
            var at = checked((int)index * 8);
            if (BinaryPrimitives.ReadUInt32BigEndian(headers.AsSpan(at)) != 0x00040006)
                continue;
            var infoOffset = BinaryPrimitives.ReadUInt32BigEndian(headers.AsSpan(at + 4));
            if ((long)infoOffset + 24 > executable.Length)
                throw new InvalidDataException("XEX execution metadata lies outside the executable.");
            var info = new byte[24];
            await executable.ReadExactlyAsync(infoOffset, info, cancellationToken);
            uint titleId = BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(12));
            var title = readTitle ? await XexTitleReader.ReadAsync(executable, titleId, cancellationToken) : null;
            return new IsoImage
            {
                Partition = partition, Root = root, PartitionOffset = partitionOffset,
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
        throw new InvalidDataException("The XEX does not contain execution metadata.");
    }

    private static async Task<IsoImage> OpenOriginalAsync(SliceVirtualFile partition, VirtualDirectory root,
        long partitionOffset, VirtualFile executable, CancellationToken cancellationToken)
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
            Partition = partition, Root = root, PartitionOffset = partitionOffset,
            IsOriginalXbox = true,
            TitleId = BinaryPrimitives.ReadUInt32LittleEndian(certificate.AsSpan(8)),
            MediaId = 0, Version = 0, BaseVersion = 0, Platform = 0, ExecutableType = 0,
            DiscNumber = 0, DiscCount = 0,
            OriginalRegion = region, OriginalRating = rating,
            DisplayTitle = title.Length == 0 ? null : title,
            TitleWarning = title.Length == 0 ? "XBE certificate has no title." : null
        };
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
                VirtualNode child = (table[at + 12] & 0x10) != 0
                    ? await ReadAsync(childName, childSector, childSize, depth + 1)
                    : new SliceVirtualFile(childName, partition, (long)childSector * 2048, childSize);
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
