using System.Buffers.Binary;
using System.Text.RegularExpressions;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.God;

public sealed class ExistingGodPackage : IDisposable
{
    private static readonly Regex PartName = new(@"^Data[0-9]{4}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly List<LocalVirtualFile> files;
    public VirtualDirectory ContentRoot { get; }
    public string PackageRelativePath { get; }
    public string ContentIdentity { get; }
    public IReadOnlyList<LocalVirtualFile> Files => files;

    private ExistingGodPackage(VirtualDirectory contentRoot, string path, List<LocalVirtualFile> files,
        string contentIdentity)
    {
        ContentRoot = contentRoot;
        PackageRelativePath = path;
        this.files = files;
        ContentIdentity = contentIdentity;
    }

    public static async Task<ExistingGodPackage> OpenAsync(string dataDirectory, CancellationToken cancellationToken)
    {
        var files = new List<LocalVirtualFile>();
        try
        {
            string directoryName = Path.GetFileName(dataDirectory);
            string name = directoryName[..^".data".Length];
            string parent = Path.GetDirectoryName(dataDirectory)!;
            string[] matches = Directory.EnumerateFiles(parent).Where(path =>
                string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException("GOD data directory must have exactly one matching header file.");
            if ((File.GetAttributes(matches[0]) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("GOD header cannot be a symbolic link.");
            var header = new LocalVirtualFile(matches[0]);
            files.Add(header);
            if (header.Length < 0x3ad)
                throw new InvalidDataException("GOD header is truncated.");
            var metadata = new byte[0x3ad];
            await header.ReadExactlyAsync(0, metadata, cancellationToken);
            if (!HasPackageSignature(metadata))
                throw new InvalidDataException("GOD header has an invalid package signature.");
            uint headerSize = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x340));
            if (headerSize < metadata.Length || headerSize > header.Length)
                throw new InvalidDataException("GOD header has an invalid declared size.");
            uint contentType = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x344));
            uint titleId = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x360));
            if (contentType is not (0x5000 or 0x7000) || titleId == 0)
                throw new InvalidDataException("GOD header has an unsupported content type or invalid title ID.");
            uint partCount = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x39d));
            ulong totalSize = BinaryPrimitives.ReadUInt64BigEndian(metadata.AsSpan(0x3a1));
            if (metadata[0x379] != 0x24 ||
                BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x3a9)) != 1 ||
                partCount is 0 or > 10000)
                throw new InvalidDataException("GOD header has an invalid SVOD descriptor or part count.");

            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            string[] entries = Directory.EnumerateFileSystemEntries(dataDirectory, "*", options)
                .Order(StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal).ToArray();
            if (entries.Length != partCount)
                throw new InvalidDataException($"GOD data directory contains {entries.Length} parts; the header requires {partCount}.");
            ulong actualSize = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                string partName = Path.GetFileName(entries[i]);
                if (!PartName.IsMatch(partName) || !string.Equals(partName, $"Data{i:D4}", StringComparison.OrdinalIgnoreCase) ||
                    (File.GetAttributes(entries[i]) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("GOD data parts must be consecutive regular files named Data0000, Data0001, and so on.");
                var part = new LocalVirtualFile(entries[i]);
                files.Add(part);
                if (part.Length == 0)
                    throw new InvalidDataException("GOD data part is empty.");
                actualSize = checked(actualSize + (ulong)part.Length);
            }
            if (actualSize != totalSize)
                throw new InvalidDataException("GOD data part sizes do not match the header.");

            string title = titleId.ToString("X8");
            string type = contentType.ToString("X8");
            string path = $"0000000000000000/{title}/{type}/{header.Name}";
            var root = new VirtualDirectory("Content", header.LastModified);
            var users = new VirtualDirectory("0000000000000000", header.LastModified);
            var titleDir = new VirtualDirectory(title, header.LastModified);
            var typeDir = new VirtualDirectory(type, header.LastModified);
            var partsDir = new VirtualDirectory(header.Name + ".data", header.LastModified);
            root.Add(users);
            users.Add(titleDir);
            titleDir.Add(typeDir);
            typeDir.Add(header);
            typeDir.Add(partsDir);
            foreach (var part in files.Skip(1))
                partsDir.Add(part);
            return new ExistingGodPackage(root, path, files, GodPackage.ComputeContentIdentity(metadata));
        }
        catch
        {
            foreach (var file in files)
                file.Dispose();
            throw;
        }
    }

    internal static bool HasPackageSignature(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith("LIVE"u8) || bytes.StartsWith("PIRS"u8) || bytes.StartsWith("CON "u8);

    public void Dispose()
    {
        foreach (var file in files)
            file.Dispose();
    }
}
