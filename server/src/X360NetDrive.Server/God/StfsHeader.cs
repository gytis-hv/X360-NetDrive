using System.Buffers.Binary;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.God;

/// <summary>Byte offsets of the STFS/SVOD package header fields this server reads or writes.</summary>
internal static class StfsLayout
{
    public const int LicenseEntry = 0x22c;
    public const int HeaderHash = 0x32c;
    public const int HeaderSize = 0x340;
    public const int ContentType = 0x344;
    public const int MetadataVersion = 0x348;
    /// <summary>Media ID, version, base version, title ID, platform, executable type, disc number and count.</summary>
    public const int MediaId = 0x354;
    public const int Version = 0x358;
    public const int BaseVersion = 0x35c;
    public const int TitleId = 0x360;
    public const int Platform = 0x364;
    public const int ExecutableType = 0x365;
    public const int DiscNumber = 0x366;
    public const int DiscCount = 0x367;
    public const int IdentityLength = 20;

    /// <summary>The volume descriptor: size byte, then SVOD fields.</summary>
    public const int DescriptorSize = 0x379;
    public const int DescriptorLength = 0x24;
    public const int MasterHash = 0x37d;
    public const int BlockCount = 0x392;
    public const int PartCount = 0x39d;
    public const int TotalPartSize = 0x3a1;
    public const int PartInfoLength = 12;
    /// <summary>0 for an STFS volume, 1 for SVOD.</summary>
    public const int DescriptorType = 0x3a9;

    public const int DisplayName = 0x411;
    public const int DisplayNameLength = 0x100;
    public const int Description = 0xd11;
    public const int Publisher = 0x1611;
    public const int Title = 0x1691;
    public const int TitleLength = 0x80;
    public const int ThumbnailSize = 0x1712;
    public const int ThumbnailStart = 0x171a;
}

/// <summary>A read-only typed view over the leading bytes of an STFS package header.</summary>
internal readonly record struct StfsHeader(byte[] Metadata)
{
    /// <summary>The minimum header length that contains every field this view exposes.</summary>
    public const int Size = 0x3ad;

    public static bool HasSignature(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith("LIVE"u8) || bytes.StartsWith("PIRS"u8) || bytes.StartsWith("CON "u8);

    /// <summary>
    /// Reads the header of a package file. Returns null when the file is not an STFS package;
    /// throws when it claims to be one but is truncated.
    /// </summary>
    public static async Task<StfsHeader?> TryReadAsync(VirtualFile file, CancellationToken cancellationToken)
    {
        if (file.Length < 4)
            return null;
        var metadata = new byte[(int)Math.Min(file.Length, Size)];
        await file.ReadExactlyAsync(0, metadata, cancellationToken);
        if (!HasSignature(metadata))
            return null;
        if (metadata.Length < Size)
            throw new InvalidDataException("Content package header is truncated.");
        return new StfsHeader(metadata);
    }

    public uint HeaderSize => UInt32(StfsLayout.HeaderSize);
    public uint Type => UInt32(StfsLayout.ContentType);
    public uint MediaId => UInt32(StfsLayout.MediaId);
    public uint Version => UInt32(StfsLayout.Version);
    public uint BaseVersion => UInt32(StfsLayout.BaseVersion);
    public uint TitleId => UInt32(StfsLayout.TitleId);
    public byte DiscNumber => Metadata[StfsLayout.DiscNumber];
    public byte DiscCount => Metadata[StfsLayout.DiscCount];
    public byte DescriptorSize => Metadata[StfsLayout.DescriptorSize];
    public uint DescriptorType => UInt32(StfsLayout.DescriptorType);
    public uint PartCount => UInt32(StfsLayout.PartCount);
    public ulong TotalPartSize => BinaryPrimitives.ReadUInt64BigEndian(Metadata.AsSpan(StfsLayout.TotalPartSize));

    /// <summary>Whether the header declares a volume descriptor of the standard size.</summary>
    public bool HasStandardDescriptor => DescriptorSize == StfsLayout.DescriptorLength;

    /// <summary>Validates a generic content package against its file and returns the title ID.</summary>
    public uint ValidateFor(VirtualFile file)
    {
        if (HeaderSize < Metadata.Length || HeaderSize > file.Length ||
            TitleId == 0 || Type == 0 || !HasStandardDescriptor || DescriptorType != 0)
            throw new InvalidDataException("Content package has invalid or unsupported STFS metadata.");
        return TitleId;
    }

    private uint UInt32(int offset) => BinaryPrimitives.ReadUInt32BigEndian(Metadata.AsSpan(offset));
}
