using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace X360NetDrive.Server.God;

/// <summary>
/// The title and disc metadata written into an unsigned GOD package header. The defaults describe a
/// single-disc Xbox 360 title.
/// </summary>
public sealed record GodMetadata(string Title, uint TitleId, uint MediaId)
{
    public const uint OriginalXboxContentType = 0x5000;
    public const uint GamesOnDemandContentType = 0x7000;

    public uint Version { get; init; }
    public uint BaseVersion { get; init; }
    public byte DiscNumber { get; init; } = 1;
    public byte DiscCount { get; init; } = 1;
    public byte Platform { get; init; }
    public byte ExecutableType { get; init; }
    public bool OriginalXbox { get; init; }

    public uint ContentType => OriginalXbox ? OriginalXboxContentType : GamesOnDemandContentType;

    /// <summary>The package file name: the title ID for original Xbox, otherwise the media ID.</summary>
    public string PackageName => (OriginalXbox ? TitleId : MediaId).ToString("X8");
}

internal static class GodHeader
{
    public const int Size = 0xb000;

    public static byte[] Build(GodMetadata info, SvodGeometry geometry, byte[] masterHash)
    {
        byte[] header = new byte[Size];
        "LIVE"u8.CopyTo(header);
        // ISO2GOD's unrestricted descriptor is metadata, not a Microsoft signature.
        header.AsSpan(StfsLayout.LicenseEntry, 8).Fill(0xff);
        Write32(StfsLayout.HeaderSize, 0xad0e);
        Write32(StfsLayout.ContentType, info.ContentType);
        Write32(StfsLayout.MetadataVersion, 2);
        Write32(StfsLayout.MediaId, info.MediaId);
        Write32(StfsLayout.Version, info.Version);
        Write32(StfsLayout.BaseVersion, info.BaseVersion);
        Write32(StfsLayout.TitleId, info.TitleId);
        header[StfsLayout.Platform] = info.Platform;
        header[StfsLayout.ExecutableType] = info.ExecutableType;
        header[StfsLayout.DiscNumber] = info.DiscNumber;
        header[StfsLayout.DiscCount] = info.DiscCount;
        SvodDescriptorPrefix.CopyTo(header, StfsLayout.DescriptorSize);
        masterHash.CopyTo(header, StfsLayout.MasterHash);
        header[StfsLayout.BlockCount] = (byte)(geometry.Blocks >> 16);
        header[StfsLayout.BlockCount + 1] = (byte)(geometry.Blocks >> 8);
        header[StfsLayout.BlockCount + 2] = (byte)geometry.Blocks;
        Write32(StfsLayout.PartCount, (uint)geometry.PartCount);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(StfsLayout.TotalPartSize), (ulong)geometry.TotalPartSize);
        Write32(StfsLayout.DescriptorType, 1);
        Encoding.BigEndianUnicode.GetBytes(info.Title, header.AsSpan(StfsLayout.DisplayName, StfsLayout.TitleLength));
        Encoding.BigEndianUnicode.GetBytes(info.Title, header.AsSpan(StfsLayout.Title, StfsLayout.TitleLength));
        SHA1.HashData(header.AsSpan(StfsLayout.ContentType, Size - StfsLayout.ContentType),
            header.AsSpan(StfsLayout.HeaderHash, 20));
        return header;

        void Write32(int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(offset), value);
    }

    /// <summary>Descriptor size (0x24) followed by the SVOD fields this server fixes: version, block layout and flags.</summary>
    private static readonly byte[] SvodDescriptorPrefix = [StfsLayout.DescriptorLength, 5, 5, 0x11];

    /// <summary>A stable identity over the fields that define the payload, independent of display title.</summary>
    public static string ComputeContentIdentity(ReadOnlySpan<byte> header)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header.Slice(StfsLayout.ContentType, 4));
        hash.AppendData(header.Slice(StfsLayout.MediaId, StfsLayout.IdentityLength));
        hash.AppendData(header.Slice(StfsLayout.DescriptorSize, StfsLayout.DescriptorLength));
        hash.AppendData(header.Slice(StfsLayout.PartCount, StfsLayout.PartInfoLength));
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
