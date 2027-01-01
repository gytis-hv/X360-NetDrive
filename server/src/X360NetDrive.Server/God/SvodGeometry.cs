namespace X360NetDrive.Server.God;

/// <summary>Fixed SVOD block/group/part sizes.</summary>
internal static class Svod
{
    public const int BlockSize = 0x1000;
    public const int BlocksPerGroup = 0xcc;
    public const int GroupsPerPart = 0xcb;
    public const int GroupBytes = BlocksPerGroup * BlockSize;
    public const long PartBytes = (long)GroupsPerPart * GroupBytes;
    public const int HashEntryBytes = 20;
}

/// <summary>Where each data part's hash index lives in the cache file, and how big each part is.</summary>
internal sealed record SvodGeometry(int Blocks, int PartCount, long[] PartOffsets, long[] PartLengths,
    long HashBytes, long TotalPartSize)
{
    private const int MaxParts = 10000;
    private const int MaxBlocks = 0xffffff;

    public static SvodGeometry For(long partitionLength)
    {
        var blocks = (partitionLength + Svod.BlockSize - 1) / Svod.BlockSize;
        if (blocks > MaxBlocks)
            throw new NotSupportedException("The SVOD block count exceeds its 24-bit field.");
        var partCount = checked((int)((partitionLength + Svod.PartBytes - 1) / Svod.PartBytes));
        if (partCount > MaxParts)
            throw new NotSupportedException("More than 10000 SVOD data parts are not supported.");

        var partOffsets = new long[partCount];
        var partLengths = new long[partCount];
        long hashBytes = 0;
        long totalPartSize = 0;
        for (int part = 0; part < partCount; part++)
        {
            long partSize = Math.Min(Svod.PartBytes, partitionLength - part * Svod.PartBytes);
            long groupCount = (partSize + Svod.GroupBytes - 1) / Svod.GroupBytes;
            partOffsets[part] = hashBytes;
            partLengths[part] = Svod.BlockSize + groupCount * Svod.BlockSize + partSize;
            hashBytes += Svod.BlockSize + groupCount * Svod.BlockSize;
            totalPartSize += partLengths[part];
        }
        return new SvodGeometry((int)blocks, partCount, partOffsets, partLengths, hashBytes, totalPartSize);
    }
}
