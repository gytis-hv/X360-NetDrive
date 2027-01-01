using System.Buffers.Binary;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Tests;

/// <summary>Shared builders for on-disk ISO/GOD library fixtures and library-page requests.</summary>
internal static class LibraryFixtures
{
    internal static DefaultHttpContext PageRequest(bool authorized, string? key = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("server.test:8081");
        context.Response.Body = new MemoryStream();
        if (authorized)
            context.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(
                Encoding.UTF8.GetBytes("admin:" + (key ?? FakePi.WebKey)));
        return context;
    }

    internal static readonly DateTime FixedTime = new(2022, 1, 2, 3, 4, 6, DateTimeKind.Utc);

    internal static void WriteMixedLibraryFixtures(string root)
    {
        WriteIso(root, "xbox.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x31);
        WriteExistingGod(root, "imports", "legacy", 0x22222222, 0x7000);
        WriteContentPackage(root, "arcade", "arcadefile", 0x11111111, 0x000D0000);
        WriteContentPackage(root, "addons", "matching-addon", 0x11111111, 0x00000002);
        WriteContentPackage(root, "addons", "unmatched-addon", 0x33333333, 0x00000002);
    }

    internal static Task<GameLibrary> OpenMixedLibrary(string root, string cache) =>
        GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, godRoot: root);

    internal static async Task CopyGodPackageAsync(VirtualDirectory sourceRoot, string contentPath, string destinationRoot)
    {
        var sourceHeader = Assert.IsAssignableFrom<VirtualFile>(sourceRoot.Find(contentPath));
        var sourceParts = Assert.IsType<VirtualDirectory>(sourceRoot.Find(contentPath + ".data"));
        string destinationHeader = Path.Combine(destinationRoot,
            contentPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(destinationHeader)!);
        await File.WriteAllBytesAsync(destinationHeader, await ReadAllAsync(sourceHeader));
        string destinationParts = destinationHeader + ".data";
        Directory.CreateDirectory(destinationParts);
        foreach (var part in sourceParts.Children)
        {
            var file = Assert.IsAssignableFrom<VirtualFile>(part);
            await File.WriteAllBytesAsync(Path.Combine(destinationParts, file.Name), await ReadAllAsync(file));
        }
    }

    internal static async Task<byte[]> ReadAllAsync(VirtualFile file)
    {
        var bytes = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(0, bytes);
        return bytes;
    }

    internal static async Task AssertGodPayloadAsync(VirtualDirectory root, uint mediaId, byte expected) =>
        Assert.Equal(expected,
            await ReadGodPayloadAsync(root, $"Content/0000000000000000/11111111/00007000/{mediaId:X8}"));

    internal static string WriteContentPackage(string root, string relative, string name, uint titleId, uint type)
    {
        string directory = Path.Combine(root, relative);
        Directory.CreateDirectory(directory);
        byte[] contents = new byte[0xb000];
        "LIVE"u8.CopyTo(contents);
        BinaryPrimitives.WriteUInt32BigEndian(contents.AsSpan(0x340), 0xad0e);
        BinaryPrimitives.WriteUInt32BigEndian(contents.AsSpan(0x344), type);
        BinaryPrimitives.WriteUInt32BigEndian(contents.AsSpan(0x360), titleId);
        contents[0x379] = 0x24;
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, contents);
        File.SetLastWriteTimeUtc(path, FixedTime);
        return path;
    }

    internal static (string Header, string Part) WriteExistingGod(
        string root, string relative, string packageName, uint titleId, uint contentType,
        uint mediaId = 0, uint version = 0, byte discNumber = 0, byte discCount = 0)
    {
        var parent = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        var dataDir = Path.Combine(parent, packageName + ".data");
        Directory.CreateDirectory(dataDir);
        var header = new byte[0xb000];
        "LIVE"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x340), 0xad0e);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x344), contentType);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x354), mediaId);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x358), version);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x360), titleId);
        header[0x366] = discNumber;
        header[0x367] = discCount;
        header[0x379] = 0x24;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x39d), 1);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(0x3a1), 4);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x3a9), 1);
        var headerPath = Path.Combine(parent, packageName);
        var partPath = Path.Combine(dataDir, "Data0000");
        File.WriteAllBytes(headerPath, header);
        File.WriteAllBytes(partPath, [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(headerPath, FixedTime);
        File.SetLastWriteTimeUtc(partPath, FixedTime);
        return (headerPath, partPath);
    }

    internal static Task<GameLibrary> OpenRoot(string root, string cache, ILogger? logger = null) =>
        GameLibrary.OpenAsync(null, root, null, cache, logger ?? NullLogger.Instance);

    internal static VirtualFile GetGodData(VirtualDirectory root, string packagePath) =>
        Assert.IsAssignableFrom<VirtualFile>(root.Find(packagePath + ".data/Data0000"));

    internal static async Task<byte> ReadGodPayloadAsync(VirtualDirectory root, string packagePath)
    {
        var bytes = new byte[1];
        // The small synthetic ISOs fit in one SVOD group, after its two hash tables.
        await GetGodData(root, packagePath).ReadExactlyAsync(0x2000 + 4 * 2048, bytes);
        return bytes[0];
    }

    internal static async Task<byte[]> ReadGodExecutableAsync(VirtualDirectory root, string packagePath, int length)
    {
        var bytes = new byte[length];
        await GetGodData(root, packagePath).ReadExactlyAsync(0x2000 + 3 * 2048, bytes);
        return bytes;
    }

    internal static async Task<string> ReadGodTitleAsync(VirtualDirectory root, string packagePath)
    {
        var header = Assert.IsAssignableFrom<VirtualFile>(root.Find(packagePath));
        var title = new byte[128];
        await header.ReadExactlyAsync(0x411, title);
        return Encoding.BigEndianUnicode.GetString(title).TrimEnd('\0');
    }

    internal static string WriteIso(string root, string relative, uint title, uint media,
        byte disc, byte discCount, byte payload, bool missingXex = false, string? displayTitle = null,
        byte[]? executableOverride = null, string executableName = "default.xex")
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var image = new byte[0x12000];
        var descriptor = image.AsSpan(0x10000, 2048);
        "MICROSOFT*XBOX*MEDIA"u8.CopyTo(descriptor);
        "MICROSOFT*XBOX*MEDIA"u8.CopyTo(descriptor[0x7EC..]);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[20..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[24..], 128);
        var table = image.AsSpan(2048, 128);
        var executable = executableOverride ?? (displayTitle is null
            ? CreateLegacyExecutable(title, media, disc, discCount)
            : XexTitleFixtures.CreateExecutable(title, XexTitleFixtures.CreateXdbf((1, displayTitle)),
                mediaId: media, discNumber: disc, discCount: discCount));
        WriteEntry(table, missingXex ? "readme.txt" : executableName, 3,
            checked((uint)executable.Length), 16);
        WriteEntry(table[64..], "payload.bin", 4, 1, 0);
        executable.CopyTo(image, 3 * 2048);
        image[4 * 2048] = payload;
        File.WriteAllBytes(path, image);
        File.SetLastWriteTimeUtc(path, FixedTime);
        return path;
    }

    internal static string WriteIsoWithContent(string root, string relative, string packageName, uint titleId, string name,
        bool addInvalidContent = false)
    {
        var path = WriteIso(root, relative, 0xFFED2000, 1, 1, 1, 0x32);
        var image = File.ReadAllBytes(path);
        Array.Resize(ref image, 0x20000);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(2048 + 64 + 2), 24);
        WriteEntry(image.AsSpan(2048 + 96, 32), "Content", 5, 128, 0);
        image[2048 + 96 + 12] = 0x10;
        var directories = new[] { "0000000000000000", "FFED2000", "FFFFFFFF" };
        for (int index = 0; index < directories.Length; index++)
        {
            var table = image.AsSpan((5 + index) * 2048, 128);
            WriteEntry(table, directories[index], (uint)(6 + index), 128, 0);
            table[12] = 0x10;
        }
        WriteEntry(image.AsSpan(8 * 2048, 128), packageName, 40, 0xb000, addInvalidContent ? (ushort)16 : (ushort)0);
        if (addInvalidContent)
        {
            WriteEntry(image.AsSpan(8 * 2048 + 64, 64), "truncated", 39, 4, 0);
            "PIRS"u8.CopyTo(image.AsSpan(39 * 2048));
        }
        var package = image.AsSpan(40 * 2048, 0xb000);
        "PIRS"u8.CopyTo(package);
        BinaryPrimitives.WriteUInt32BigEndian(package[0x340..], 0xad0e);
        BinaryPrimitives.WriteUInt32BigEndian(package[0x344..], 2);
        BinaryPrimitives.WriteUInt32BigEndian(package[0x360..], titleId);
        package[0x379] = 0x24;
        Encoding.BigEndianUnicode.GetBytes(name).CopyTo(package[0x411..]);
        File.WriteAllBytes(path, image);
        File.SetLastWriteTimeUtc(path, FixedTime);
        return path;
    }

    internal static void AddInstallerRootFile(string path, string name, bool validUpdate)
    {
        var image = File.ReadAllBytes(path);
        Array.Resize(ref image, 0x40000);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x10000 + 24), 256);
        // The root's second entry (payload.bin) links on to the new one, 128 bytes into the directory.
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(2048 + 64 + 2), 32);
        WriteEntry(image.AsSpan(2048 + 128, 128), name, 80, 0xb000, 0);
        if (validUpdate)
        {
            var package = image.AsSpan(80 * 2048, 0xb000);
            "PIRS"u8.CopyTo(package);
            BinaryPrimitives.WriteUInt32BigEndian(package[0x340..], 0xad0e);
            BinaryPrimitives.WriteUInt32BigEndian(package[0x344..], 0x000b0000);
            BinaryPrimitives.WriteUInt32BigEndian(package[0x354..], 0x22222222);
            BinaryPrimitives.WriteUInt32BigEndian(package[0x35c..], 2);
            BinaryPrimitives.WriteUInt32BigEndian(package[0x360..], 0x11111111);
            package[0x379] = 0x24;
        }
        File.WriteAllBytes(path, image);
        File.SetLastWriteTimeUtc(path, FixedTime);
    }

    internal static void WriteDiscSetIso(string root, string relative, uint titleId, uint mediaId, byte disc,
        uint version, uint[] mediaIds, uint? discSetSize = null, uint discSetOffset = 128, byte payload = 0x31)
    {
        var xex = new byte[256];
        "XEX2"u8.CopyTo(xex);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(20), 2);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(24), 0x00040006);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(28), 64);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(32), 0x000406ff);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(36), discSetOffset);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(64), mediaId);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(68), version);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(76), titleId);
        xex[82] = disc;
        xex[83] = (byte)mediaIds.Length;
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(128), discSetSize ?? (uint)(4 + mediaIds.Length * 16));
        for (int index = 0; index < mediaIds.Length; index++)
            BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(144 + index * 16), mediaIds[index]);
        WriteIso(root, relative, titleId, mediaId, disc, (byte)mediaIds.Length, payload, executableOverride: xex);
    }

    internal static byte[] CreateLegacyExecutable(uint title, uint media, byte disc, byte discCount)
    {
        var xex = new byte[64];
        "XEX2"u8.CopyTo(xex);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(24), 0x00040006);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(28), 40);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(40), media);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(52), title);
        xex[56] = 0x57;
        xex[57] = 0xA3;
        xex[58] = disc;
        xex[59] = discCount;
        return xex;
    }

    internal static byte[] CreateOriginalExecutable(uint titleId, string title)
    {
        var xbe = new byte[0x200];
        "XBEH"u8.CopyTo(xbe);
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x104), 0x10000);
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x118), 0x10180);
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x180), 92);
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x188), titleId);
        Encoding.Unicode.GetBytes(title).CopyTo(xbe.AsSpan(0x18c, 80));
        return xbe;
    }

    internal static void WriteEntry(Span<byte> table, string name, uint sector, uint size, ushort right)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(table[2..], right);
        BinaryPrimitives.WriteUInt32LittleEndian(table[4..], sector);
        BinaryPrimitives.WriteUInt32LittleEndian(table[8..], size);
        var nameBytes = Encoding.Latin1.GetBytes(name);
        table[13] = checked((byte)nameBytes.Length);
        nameBytes.CopyTo(table[14..]);
    }

    /// <summary>The package <see cref="WriteMixedLibraryFixtures"/> makes from its ISO.</summary>
    internal const string MixedLibraryIsoPackage = "Content/0000000000000000/11111111/00007000/AAAA0001";

    /// <summary>Whether a library of <see cref="WriteMixedLibraryFixtures"/> is still open: a released one refuses to be read.</summary>
    internal static async Task<bool> IsOpenAsync(GameLibrary library)
    {
        try
        {
            await ReadGodPayloadAsync(library.Root, MixedLibraryIsoPackage);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Waits (up to 20 seconds) for something another thread does.</summary>
    internal static async Task EventuallyAsync(Func<bool> condition)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(20); !condition(); await Task.Delay(10))
            Assert.True(DateTime.UtcNow < deadline, "The expected state was not reached.");
    }

    internal sealed class RecordingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}
