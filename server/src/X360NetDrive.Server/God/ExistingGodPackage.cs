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

    private const int MaxParts = 10000;

    public static async Task<ExistingGodPackage> OpenAsync(string dataDirectory, CancellationToken cancellationToken)
    {
        // files[0] is the header file; the rest are its data parts in order.
        var files = new List<LocalVirtualFile>();
        try
        {
            var header = await OpenHeaderAsync(dataDirectory, files, cancellationToken);
            OpenParts(dataDirectory, header, files);
            return Assemble(files, header);
        }
        catch
        {
            foreach (var file in files)
                file.Dispose();
            throw;
        }
    }

    /// <summary>Finds and validates the header file that sits beside a <c>.data</c> directory.</summary>
    private static async Task<StfsHeader> OpenHeaderAsync(string dataDirectory, List<LocalVirtualFile> files,
        CancellationToken cancellationToken)
    {
        string name = Path.GetFileName(dataDirectory)[..^".data".Length];
        string parent = Path.GetDirectoryName(dataDirectory)!;
        string[] matches = Directory.EnumerateFiles(parent).Where(path =>
            string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException("GOD data directory must have exactly one matching header file.");
        if ((File.GetAttributes(matches[0]) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("GOD header cannot be a symbolic link.");
        var file = new LocalVirtualFile(matches[0]);
        files.Add(file);
        if (file.Length < StfsHeader.Size)
            throw new InvalidDataException("GOD header is truncated.");
        var metadata = new byte[StfsHeader.Size];
        await file.ReadExactlyAsync(0, metadata, cancellationToken);
        if (!StfsHeader.HasSignature(metadata))
            throw new InvalidDataException("GOD header has an invalid package signature.");
        var header = new StfsHeader(metadata);
        if (header.HeaderSize < metadata.Length || header.HeaderSize > file.Length)
            throw new InvalidDataException("GOD header has an invalid declared size.");
        if (header.Type is not (GodMetadata.OriginalXboxContentType or GodMetadata.GamesOnDemandContentType) ||
            header.TitleId == 0)
            throw new InvalidDataException("GOD header has an unsupported content type or invalid title ID.");
        if (!header.HasStandardDescriptor || header.DescriptorType != 1 ||
            header.PartCount is 0 or > MaxParts)
            throw new InvalidDataException("GOD header has an invalid SVOD descriptor or part count.");
        return header;
    }

    /// <summary>Opens <c>Data0000</c>…<c>DataNNNN</c> and checks they match the header's part count and total size.</summary>
    private static void OpenParts(string dataDirectory, StfsHeader header, List<LocalVirtualFile> files)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        string[] entries = Directory.EnumerateFileSystemEntries(dataDirectory, "*", options)
            .Order(StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal).ToArray();
        if (entries.Length != header.PartCount)
            throw new InvalidDataException($"GOD data directory contains {entries.Length} parts; the header requires {header.PartCount}.");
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
            // Parts are read only when a console asks for them, and a library can hold thousands.
            part.Release();
        }
        if (actualSize != header.TotalPartSize)
            throw new InvalidDataException("GOD data part sizes do not match the header.");
    }

    private static ExistingGodPackage Assemble(List<LocalVirtualFile> files, StfsHeader header)
    {
        var headerFile = files[0];
        string title = header.TitleId.ToString("X8");
        string type = header.Type.ToString("X8");
        var root = ContentLayout.Create(title, type, headerFile.LastModified, out var typeDir);
        var partsDir = new VirtualDirectory(headerFile.Name + ".data", headerFile.LastModified);
        typeDir.Add(headerFile);
        typeDir.Add(partsDir);
        foreach (var part in files.Skip(1))
            partsDir.Add(part);
        return new ExistingGodPackage(root, $"0000000000000000/{title}/{type}/{headerFile.Name}", files,
            GodHeader.ComputeContentIdentity(header.Metadata));
    }

    public void Dispose()
    {
        foreach (var file in files)
            file.Dispose();
    }
}
