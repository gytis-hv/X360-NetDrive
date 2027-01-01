using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using X360NetDrive.Server.Fat;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Storage;
using static X360NetDrive.Server.Tests.GodPackageFixtures;

namespace X360NetDrive.Server.Tests;

/// <summary>
/// Whole-output characterization tests: any change to the exported FAT32 or SVOD bytes changes these hashes.
/// Refactors of the builders must leave them untouched.
/// </summary>
public sealed class GoldenImageTests
{
    private static readonly DateTimeOffset Modified = new(2022, 8, 9, 10, 11, 12, TimeSpan.Zero);

    [Fact]
    public async Task Fat32Disk_ImageBytesAreStable()
    {
        var root = new VirtualDirectory("", Modified);
        var content = new VirtualDirectory("Content", Modified);
        var nested = new VirtualDirectory("0000000000000000", Modified.AddDays(1));
        root.Add(content);
        content.Add(nested);
        int seed = 1;
        foreach (var size in new[] { 0, 1, 4095, 65535, 65536, 65537, 300_000 })
            nested.Add(new MemoryVirtualFile($"payload-{size}.bin", Pattern(size, seed++), Modified.AddHours(seed)));
        // Names that collide on their 8.3 alias and names that need long-name entries.
        foreach (var name in new[] { "Long File Name One.txt", "Long File Name Two.txt", "LONGFI~1.TXT", "ünïcode — name.dat", "a.b.c.d" })
            root.Add(new MemoryVirtualFile(name, Pattern(100 + name.Length, seed++), Modified.AddMinutes(seed)));
        for (int i = 0; i < 60; i++)
            content.Add(new MemoryVirtualFile($"entry-{i:D3}-with-a-rather-long-name.bin", Pattern(i * 37, seed++), Modified));

        var disk = new Fat32Disk(root, "GOLDEN", 0xCAFEF00D);

        Assert.Equal(Expected.FatLength, disk.Length);
        Assert.Equal(Expected.FatHash, await HashAsync(disk, 64 * 1024 * 1024));
    }

    [Fact]
    public async Task GodPackage_MultiGroupSinglePartBytesAreStable()
    {
        var bytes = PartitionBytes(0x28_0000 + 0x1800);
        var partition = new MemoryVirtualFile("golden.iso", bytes, Modified);
        using var temporary = new TemporaryDirectory();
        using var package = await CreateGodAsync(partition, "Golden Title", 0x4D530001, 0x0BADF00D,
            temporary.Path, version: 0x00010002, baseVersion: 0x00010001, discNumber: 1, discCount: 2,
            platform: 0x11, executableType: 0x22);

        Assert.Equal(Expected.GodPath, package.PackageRelativePath);
        Assert.Equal(Expected.GodHash, await HashPackageAsync(package));
    }

    [Fact]
    public async Task GodPackage_TwoPartBytesAreStable()
    {
        const long partBytes = 0xCBL * 0xCC * 0x1000;
        var source = new SparseVirtualFile("golden-two-part.iso", partBytes + 0x2000);
        var descriptor = new byte[0x800];
        Encoding.ASCII.GetBytes("MICROSOFT*XBOX*MEDIA").CopyTo(descriptor, 0);
        Encoding.ASCII.GetBytes("MICROSOFT*XBOX*MEDIA").CopyTo(descriptor, 0x7EC);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(24), 1);
        source.Write(0x10000, descriptor);
        source.Write(partBytes - 4, [0xFE, 0xED, 0xFA, 0xCE]);
        source.Write(partBytes, [0xDE, 0xAD, 0xBE, 0xEF]);
        using var temporary = new TemporaryDirectory();
        using var package = await CreateGodAsync(source, "Golden Two Part", 0x4D530002, 0x0BADF00E,
            temporary.Path, cancellationToken: CancellationToken.None);

        Assert.Equal(Expected.TwoPartHash, await HashPackageAsync(package));
    }

    private static async Task<string> HashPackageAsync(GodPackage package)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var stack = new Stack<VirtualNode>();
        var files = new List<(string Path, VirtualFile File)>();
        void Walk(VirtualDirectory directory, string path)
        {
            foreach (var child in directory.Children.OrderBy(n => n.Name, StringComparer.Ordinal))
            {
                if (child is VirtualDirectory sub) Walk(sub, $"{path}/{child.Name}");
                else files.Add(($"{path}/{child.Name}", (VirtualFile)child));
            }
        }
        Walk(package.ContentRoot, "Content");
        foreach (var (path, file) in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"{path}:{file.Length}\n"));
            await AppendAsync(hash, file, file.Length);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task<string> HashAsync(VirtualFile file, long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await AppendAsync(hash, file, length);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task AppendAsync(IncrementalHash hash, VirtualFile file, long length)
    {
        var buffer = new byte[1 << 20];
        for (long offset = 0; offset < length; )
        {
            int count = (int)Math.Min(buffer.Length, length - offset);
            await file.ReadExactlyAsync(offset, buffer.AsMemory(0, count));
            hash.AppendData(buffer.AsSpan(0, count));
            offset += count;
        }
    }

    private static byte[] Pattern(int length, int seed)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length; i++)
            bytes[i] = (byte)(i * 31 + i / 7 + seed * 13);
        return bytes;
    }

    private static byte[] PartitionBytes(int length)
    {
        var bytes = Pattern(length, 5);
        var descriptor = bytes.AsSpan(0x10000, 0x800);
        descriptor.Clear();
        Encoding.ASCII.GetBytes("MICROSOFT*XBOX*MEDIA").AsSpan().CopyTo(descriptor);
        Encoding.ASCII.GetBytes("MICROSOFT*XBOX*MEDIA").AsSpan().CopyTo(descriptor[0x7EC..]);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[20..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[24..], 1);
        return bytes;
    }

    private static class Expected
    {
        public const long FatLength = 4304019456;
        public const string FatHash = "CF00E394A5E88CB3C588606484227A860A0F0894D78B56CED3C058B315FC8048";
        public const string GodPath = "0000000000000000/4D530001/00007000/0BADF00D";
        public const string GodHash = "5374A9ADA5452459B3AC6B498A0220955EC8AD4181E8B2FB589FB0FF350C710C";
        public const string TwoPartHash = "57CD105BD2C3695E46AFFC26AD045B68DBD5846E2852587E391333B313B3483E";
    }
}
