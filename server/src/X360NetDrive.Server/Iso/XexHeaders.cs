using System.Buffers.Binary;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Iso;

/// <summary>The XEX2 fixed prefix and its optional-header (key, value) table.</summary>
internal sealed class XexHeaders
{
    private const int PrefixLength = 24;
    private const int MaxEntries = 4096;

    public byte[] Prefix { get; }
    public IReadOnlyList<(uint Key, uint Value)> Entries { get; }

    private XexHeaders(byte[] prefix, List<(uint, uint)> entries)
    {
        Prefix = prefix;
        Entries = entries;
    }

    public uint ImageOffset => BinaryPrimitives.ReadUInt32BigEndian(Prefix.AsSpan(8));
    public uint SecurityOffset => BinaryPrimitives.ReadUInt32BigEndian(Prefix.AsSpan(16));

    public static async Task<XexHeaders> ReadAsync(VirtualFile executable, string notXexMessage,
        string invalidTableMessage, CancellationToken cancellationToken)
    {
        var prefix = new byte[PrefixLength];
        await executable.ReadExactlyAsync(0, prefix, cancellationToken);
        if (!prefix.AsSpan(0, 4).SequenceEqual("XEX2"u8))
            throw new InvalidDataException(notXexMessage);
        uint count = BinaryPrimitives.ReadUInt32BigEndian(prefix.AsSpan(20));
        if (count > MaxEntries || PrefixLength + count * 8L > executable.Length)
            throw new InvalidDataException(invalidTableMessage);
        var table = new byte[checked((int)count * 8)];
        await executable.ReadExactlyAsync(PrefixLength, table, cancellationToken);
        var entries = new List<(uint, uint)>((int)count);
        for (int at = 0; at < table.Length; at += 8)
            entries.Add((BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(at)),
                BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(at + 4))));
        return new XexHeaders(prefix, entries);
    }

    /// <summary>The value of the first entry with this key, if any.</summary>
    public uint? Find(uint key)
    {
        foreach (var (entryKey, value) in Entries)
            if (entryKey == key)
                return value;
        return null;
    }

    /// <summary>Indexes the table by key, rejecting duplicate keys.</summary>
    public Dictionary<uint, uint> ToUniqueMap()
    {
        var map = new Dictionary<uint, uint>();
        foreach (var (key, value) in Entries)
            if (!map.TryAdd(key, value))
                throw new InvalidDataException("Duplicate XEX optional-header key.");
        return map;
    }
}
