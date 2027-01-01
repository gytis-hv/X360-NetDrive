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
        const int textEnd = StfsLayout.ThumbnailStart;
        if (file.Length < textEnd)
            return null;
        var bytes = new byte[textEnd];
        await file.ReadExactlyAsync(0, bytes, cancellationToken);
        if (!StfsHeader.HasSignature(bytes))
            return null;
        var header = new StfsHeader(bytes);
        if (header.HeaderSize < textEnd || header.HeaderSize > file.Length)
            return null;
        uint size = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(StfsLayout.ThumbnailSize));
        byte[]? icon = null;
        if (size is >= 8 and <= 65536 && header.HeaderSize - textEnd >= size)
        {
            var data = new byte[(int)size];
            await file.ReadExactlyAsync(textEnd, data, cancellationToken);
            if (data.AsSpan(0, 8).SequenceEqual(Png.Signature))
                icon = data;
        }
        return new PackageDisplayMetadata(
            ReadText(bytes, StfsLayout.DisplayName, StfsLayout.DisplayNameLength) ??
                ReadText(bytes, StfsLayout.Title, StfsLayout.TitleLength),
            ReadText(bytes, StfsLayout.Description, StfsLayout.DisplayNameLength),
            ReadText(bytes, StfsLayout.Publisher, StfsLayout.TitleLength),
            header.MediaId.ToString("X8"), header.DiscNumber, header.DiscCount, icon)
            { Version = header.Version };
    }

    private static string? ReadText(byte[] bytes, int offset, int length)
    {
        string value = Encoding.BigEndianUnicode.GetString(bytes, offset, length).Split('\0')[0].Trim();
        return value.Length == 0 ? null : value;
    }
}
