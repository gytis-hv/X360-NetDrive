using System.Buffers.Binary;
using System.Text;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.God;

public sealed record PackageDisplayMetadata(string? Name, string? Description, string? Publisher,
    string MediaId, byte DiscNumber, byte DiscCount, byte[]? Icon)
{
    public uint Version { get; init; }
    public static async Task<PackageDisplayMetadata?> ReadAsync(VirtualFile file, CancellationToken cancellationToken)
    {
        const int textEnd = 0x171a;
        if (file.Length < textEnd)
            return null;
        var header = new byte[textEnd];
        await file.ReadExactlyAsync(0, header, cancellationToken);
        if (!ExistingGodPackage.HasPackageSignature(header))
            return null;
        uint headerSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x340));
        if (headerSize < textEnd || headerSize > file.Length)
            return null;
        static string? ReadText(byte[] bytes, int offset, int length)
        {
            string value = Encoding.BigEndianUnicode.GetString(bytes, offset, length).Split('\0')[0].Trim();
            return value.Length == 0 ? null : value;
        }
        uint size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x1712));
        byte[]? icon = null;
        if (size is >= 8 and <= 65536 && headerSize - textEnd >= size)
        {
            var data = new byte[(int)size];
            await file.ReadExactlyAsync(textEnd, data, cancellationToken);
            if (data.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                icon = data;
        }
        return new PackageDisplayMetadata(
            ReadText(header, 0x411, 0x100) ?? ReadText(header, 0x1691, 0x80),
            ReadText(header, 0xd11, 0x100), ReadText(header, 0x1611, 0x80),
            BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x354)).ToString("X8"),
            header[0x366], header[0x367], icon)
            { Version = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x358)) };
    }
}
