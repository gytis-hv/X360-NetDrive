using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using X360NetDrive.Server.Fat;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Iso;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

public sealed record LibraryGame(string Source, string Title, string TitleId, string MediaId,
    byte DiscNumber, byte DiscCount, string LaunchPath, string? GodPackage)
{
    [JsonIgnore] public byte[]? Icon { get; init; }
    public bool IsOriginalXbox { get; init; }
    public long SourceBytes { get; init; }
    public uint? OriginalRegion { get; init; }
    public uint? OriginalRating { get; init; }
    public uint Version { get; init; }
    public uint[] DiscMediaIds { get; init; } = [];
    public bool ContentOnly { get; init; }
    public string? ContentIdentity { get; init; }
}

public sealed record ExcludedIso(string Source, string Reason);
public sealed record LibraryWarning(string Source, string Reason);
public sealed record LibraryDuplicate(string Source, string CanonicalSource, string Reason);
public sealed record ImportedGod(string Source, string PackagePath)
{
    [JsonIgnore] public PackageDisplayMetadata? Display { get; init; }
    public string? ContentIdentity { get; init; }
    public long SourceBytes { get; init; }
}
public sealed record ImportedContent(string Source, string PackagePath)
{
    [JsonIgnore] public PackageDisplayMetadata? Display { get; init; }
}
public sealed record AvailableContent(string Name, string Source, string PackagePath);
public sealed record LibraryVolumeInfo(VirtualDirectory Root, LibraryGame[] Games,
    ImportedGod[] GodPackages, ImportedContent[] ContentPackages);
public sealed record SelectableGame(string Id, string Title, string TitleId, string Kind, string Source,
    string Platform, string? MediaId, byte DiscNumber, byte DiscCount, long? SourceBytes,
    string? Publisher, string? Description, string? Region, string? Rating)
{
    [JsonIgnore] public byte[]? Icon { get; init; }
    public bool HasIcon => Icon is not null;
    public IReadOnlyList<AvailableContent> AvailableContent { get; init; } = [];
    public uint Version { get; init; }
    public uint[] DiscMediaIds { get; init; } = [];
    public bool ContentOnly { get; init; }
    public string? ContentIdentity { get; init; }
}

public sealed class IsoLibrary : IDisposable
{
    private readonly List<IDisposable> resources;
    public VirtualDirectory Root => Volumes[0].Root;
    public IReadOnlyList<LibraryVolumeInfo> Volumes { get; }
    public IReadOnlyList<LibraryGame> Games { get; }
    public IReadOnlyList<ExcludedIso> Excluded { get; }
    public IReadOnlyList<LibraryWarning> Warnings { get; }
    public IReadOnlyList<ImportedGod> GodPackages { get; }
    public IReadOnlyList<ImportedContent> ContentPackages { get; }
    public string Snapshot { get; }
    public bool IsSingleIso { get; }
    public bool SelectionOnly { get; }
    public bool AutoLibrary { get; }
    public bool GodOnly { get; }
    public int SectorBytes { get; }
    public IReadOnlyList<LibraryDuplicate> Duplicates { get; }
    public IReadOnlyList<SelectableGame> Catalog { get; }
    public IReadOnlyList<GameGroup> GameGroups { get; }
    private readonly VirtualDirectory fullRoot;
    private readonly LibraryItem[] items;
    private readonly Dictionary<string, (string Path, string Source)[]> versionPaths = new(StringComparer.Ordinal);
    private readonly HashSet<string> conflictingVersions = new(StringComparer.Ordinal);

    private IsoLibrary(LibraryVolumeInfo[] volumes, LibraryGame[] games, ExcludedIso[] excluded,
        LibraryWarning[] warnings, ImportedGod[] godPackages, ImportedContent[] contentPackages,
        string snapshot, bool isSingleIso, List<IDisposable> resources, VirtualDirectory fullRoot,
        LibraryItem[] items, bool selectionOnly, bool autoLibrary, bool godOnly, int sectorBytes)
    {
        Volumes = volumes;
        Games = games;
        Excluded = excluded;
        Warnings = warnings;
        GodPackages = godPackages;
        ContentPackages = contentPackages;
        Snapshot = snapshot;
        IsSingleIso = isSingleIso;
        this.resources = resources;
        this.fullRoot = fullRoot;
        this.items = items;
        SelectionOnly = selectionOnly;
        AutoLibrary = autoLibrary;
        GodOnly = godOnly;
        SectorBytes = sectorBytes;
        var catalog = selectionOnly ? BuildCatalog(items, games, godPackages, contentPackages) : [];
        if (autoLibrary)
        {
            var canonical = GameGrouping.Deduplicate(catalog);
            Catalog = canonical.Games;
            Duplicates = canonical.Duplicates;
        }
        else
        {
            Catalog = catalog;
            Duplicates = [];
        }
        GameGroups = selectionOnly ? GameGrouping.Build(Catalog, autoLibrary) : [];
        if (autoLibrary)
        {
            var itemsBySource = items.ToDictionary(item => (item.Kind, item.Source));
            var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var version in GameGroups.SelectMany(group => group.Versions))
            {
                var paths = version.Discs.SelectMany(disc =>
                    itemsBySource[(disc.Kind, disc.Source)].Paths.Select(path => (Path: path, disc.Source))).ToArray();
                versionPaths.Add(version.Id, paths);
                foreach (var (path, _) in paths)
                {
                    if (owners.TryGetValue(path, out var owner))
                    {
                        conflictingVersions.Add(owner);
                        conflictingVersions.Add(version.Id);
                    }
                    else
                        owners.Add(path, version.Id);
                }
            }
            var included = SelectItems([]);
            var initialRoot = LibraryCapacity.Project(fullRoot, included);
            _ = new Fat32Disk(initialRoot, sectorBytes: sectorBytes);
            Volumes = [new LibraryVolumeInfo(initialRoot,
                included.Where(item => item.Kind == "iso").Select(item => games[item.Index]).ToArray(),
                included.Where(item => item.Kind == "god").Select(item => godPackages[item.Index]).ToArray(),
                included.Where(item => item.Kind == "content").Select(item => contentPackages[item.Index]).ToArray())];
        }
    }

    public static async Task<IsoLibrary> OpenAsync(string? isoPath, string? isoRoot,
        string? titleName, bool includeGod, string cacheDirectory, ILogger logger,
        CancellationToken cancellationToken = default, bool isoMetadataLayout = true, string? godRoot = null,
        bool selectionOnly = false, bool godOnly = false, int sectorBytes = Fat32Disk.SectorSize,
        bool autoLibrary = false)
    {
        selectionOnly |= autoLibrary;
        godOnly |= autoLibrary;
        long maximumDiskBytes = Fat32Disk.GetMaximumDiskBytes(sectorBytes);
        if (godOnly && selectionOnly && !autoLibrary)
            throw new ArgumentException("--god-only is a standalone hardware-test export and cannot be combined with --selection-only.");
        if (sectorBytes != Fat32Disk.SectorSize && !godOnly)
            throw new ArgumentException("4096-byte sectors require --god-only true; normal and selection exports remain 512-byte.");
        includeGod |= godOnly;
        bool single = !string.IsNullOrWhiteSpace(isoPath);
        bool recursive = !string.IsNullOrWhiteSpace(isoRoot);
        bool importGod = !string.IsNullOrWhiteSpace(godRoot);
        if ((single && recursive) || (!single && !recursive && !importGod))
            throw new ArgumentException("Supply --iso <file>, --iso-root <directory>, or --god-root <directory>; --iso and --iso-root are mutually exclusive.");
        if (!single && titleName is not null)
            throw new ArgumentException("--title is only supported with --iso.");

        string? selectedPath = recursive ? isoRoot : isoPath;
        string source = selectedPath is null ? "" : Path.GetFullPath(selectedPath);
        string[] paths = [];
        if (recursive || (single && Directory.Exists(source)))
        {
            if (!Directory.Exists(source))
                throw new DirectoryNotFoundException($"ISO root does not exist: {source}");
            paths = Directory.EnumerateFiles(source, "*.iso", new EnumerationOptions
            {
                RecurseSubdirectories = recursive, IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint, MatchCasing = MatchCasing.CaseInsensitive
            }).Order(StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal).ToArray();
            if (paths.Length == 0 && !importGod)
                throw new InvalidDataException("No ISO files were found in the selected directory.");
            if (single && paths.Length != 1)
                throw new ArgumentException("The --iso directory must contain exactly one ISO; use --iso-root for a library.");
        }
        else if (single)
            paths = [source];

        var resources = new List<IDisposable>();
        bool published = false;
        try
        {
            var games = new List<LibraryGame>();
            var excluded = new List<ExcludedIso>();
            var warnings = new List<LibraryWarning>();
            var virtualPaths = new List<string>();
            var identities = new List<LibraryIdentity>();
            var importedGod = new List<ImportedGod>();
            var importedContent = new List<ImportedContent>();
            var isoRoots = new List<(string Source, VirtualDirectory Root)>();
            var itemRoots = new Dictionary<(string Kind, string Source), VirtualDirectory>();
            var godIdentities = new List<LibraryIdentity>();
            var folderGroups = new Dictionary<string, (int FirstIndex, int Count)>(StringComparer.OrdinalIgnoreCase);
            var tree = new VirtualDirectory("Games", DateTimeOffset.UnixEpoch);
            VirtualDirectory? content = null;
            DateTimeOffset lastModified = DateTimeOffset.MinValue;
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relative = (recursive ? Path.GetRelativePath(source, path) : Path.GetFileName(path))
                    .Replace(Path.DirectorySeparatorChar, '/');
                LocalVirtualFile? file = null;
                GodPackage? god = null;
                try
                {
                    logger.LogInformation("Indexing ISO {Source}", relative);
                    file = new LocalVirtualFile(path);
                    var iso = await IsoImage.OpenAsync(file, cancellationToken, readTitle: isoMetadataLayout || selectionOnly);
                    if (iso.DiscSetWarning is not null)
                        ReportWarning(relative, iso.DiscSetWarning);
                    string title = titleName ?? (isoMetadataLayout || iso.IsOriginalXbox ? iso.DisplayTitle : null)
                        ?? Path.GetFileNameWithoutExtension(path);
                    if (autoLibrary && titleName is null &&
                        (iso.TitleId == 0xffed2000 || IsExplicitInstallDisc(relative)))
                    {
                        title = MakeInstallerTitle(relative, out bool truncated);
                        if (truncated)
                            ReportWarning(relative, "Installer display title truncated to fit its GOD header.");
                    }
                    if (single && (!isoMetadataLayout || titleName is not null) && title.IndexOfAny(['/', '\\']) >= 0)
                        throw new ArgumentException("The --title value must be a single directory name.");
                    if ((isoMetadataLayout || iso.IsOriginalXbox) && titleName is null && iso.DisplayTitle is null)
                        ReportWarning(relative, $"Using ISO filename for display title: {iso.TitleWarning}");
                    string virtualPath;
                    if (isoMetadataLayout || iso.IsOriginalXbox)
                    {
                        string safeTitle = MakeTitleComponent(title);
                        if (safeTitle != title)
                            ReportWarning(relative, $"Display title normalized for FAT folder name: {safeTitle}");
                        string metadataSuffix = iso.TitleId == 0 ? string.Empty : $"[{iso.TitleId:X8}]";
                        if (iso.DiscNumber != 0 && iso.DiscCount != 0 &&
                            (iso.DiscNumber != 1 || iso.DiscCount != 1))
                            metadataSuffix += $"[Disc {iso.DiscNumber} of {iso.DiscCount}]";
                        if (iso.MediaId != 0)
                            metadataSuffix += $"[{iso.MediaId:X8}]";
                        string folder = metadataSuffix.Length == 0 ? safeTitle : $"{safeTitle} {metadataSuffix}";
                        string category = iso.IsOriginalXbox ? "Original" : "ISOs";
                        string basePath = $"{category}/{folder}";
                        if (folderGroups.TryGetValue(basePath, out var group))
                        {
                            int sequence = group.Count + 1;
                            if (group.Count == 1)
                            {
                                string firstPath = $"{category}/{folder} (1)";
                                (tree.Find(category) as VirtualDirectory ?? throw new InvalidDataException(
                                    "Metadata folder parent is missing.")).RenameChild(folder, $"{folder} (1)");
                                virtualPaths[group.FirstIndex] = firstPath;
                                if (!godOnly)
                                    games[group.FirstIndex] = games[group.FirstIndex] with
                                    {
                                        LaunchPath = $"Games/{firstPath}/{Path.GetFileName(games[group.FirstIndex].LaunchPath)}"
                                    };
                                identities[group.FirstIndex] = identities[group.FirstIndex] with
                                {
                                    VirtualPath = firstPath
                                };
                            }
                            virtualPath = basePath;
                            do
                            {
                                virtualPath = $"{basePath} ({sequence++})";
                            }
                            while (virtualPaths.Contains(virtualPath, StringComparer.OrdinalIgnoreCase));
                            folderGroups[basePath] = (group.FirstIndex, sequence - 1);
                            ReportWarning(relative, $"Duplicate ISO metadata folder Games/{basePath}; exposed as Games/{virtualPath}.");
                        }
                        else
                        {
                            folderGroups.Add(basePath, (games.Count, 1));
                            virtualPath = basePath;
                        }
                    }
                    else
                        virtualPath = recursive ? relative[..^4] : title;
                    if (virtualPaths.Any(existing =>
                        string.Equals(existing, virtualPath, StringComparison.OrdinalIgnoreCase) ||
                        existing.StartsWith(virtualPath + "/", StringComparison.OrdinalIgnoreCase) ||
                        virtualPath.StartsWith(existing + "/", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException($"ISO export paths overlap at Games/{virtualPath}.");
                    string[] segments = virtualPath.Split('/');
                    var candidate = new VirtualDirectory("", file.LastModified);
                    var leaf = candidate;
                    foreach (var segment in segments)
                    {
                        var next = new VirtualDirectory(segment, file.LastModified);
                        leaf.Add(next);
                        leaf = next;
                    }
                    foreach (var child in iso.Root.Children)
                        leaf.Add(child);
                    if (!godOnly)
                        ValidateCandidate(candidate);
                    if (includeGod)
                    {
                        if (autoLibrary && iso.TitleId == 0)
                            throw new InvalidDataException("Automatic GOD export requires a nonzero title ID; ISO execution metadata is missing or invalid.");
                        if (!iso.IsOriginalXbox && iso.DiscNumber == 0 && iso.DiscCount == 0)
                            ReportWarning(relative, "Disc number and count are unspecified (0/0); preserving the original metadata in the GOD header.");
                        if (title.Length > GodPackage.MaxTitleCodeUnits)
                            ReportWarning(relative, "GOD header display title truncated to fit its UTF-16 field; the catalog retains the full title.");
                        using var scanFile = new LocalVirtualFile(path, sequentialScan: true);
                        var scanPartition = new SliceVirtualFile(iso.Partition.Name, scanFile,
                            iso.PartitionOffset, iso.Partition.Length);
                        god = await GodPackage.CreateAsync(iso.Partition, title, iso.TitleId, iso.MediaId,
                            cacheDirectory, version: iso.Version, baseVersion: iso.BaseVersion,
                            discNumber: iso.IsOriginalXbox ? (byte)1 : iso.DiscNumber,
                            discCount: iso.IsOriginalXbox ? (byte)1 : iso.DiscCount,
                            platform: iso.Platform, executableType: iso.ExecutableType,
                            originalXbox: iso.IsOriginalXbox,
                            cacheKey: autoLibrary ? JsonSerializer.Serialize(new
                            {
                                file.SourcePath, file.Length, Modified = file.LastModified.UtcTicks,
                                iso.PartitionOffset, PartitionBytes = iso.Partition.Length
                            }) : null,
                            scanPartition: scanPartition,
                            cancellationToken: cancellationToken);
                        if (!autoLibrary && (content?.Find(god.PackageRelativePath) is not null ||
                            content?.Find(god.PackageRelativePath + ".data") is not null))
                        {
                            string reason = $"Duplicate GOD package path: Content/{god.PackageRelativePath}";
                            if ((!isoMetadataLayout && !iso.IsOriginalXbox) || godOnly)
                                throw new InvalidDataException(reason);
                            ReportWarning(relative, $"{reason}; keeping the ISO view without an additional GOD package.");
                            god.Dispose();
                            god = null;
                        }
                    }
                    var parent = tree;
                    foreach (var segment in segments[..^1])
                    {
                        if (parent.Find(segment) is VirtualDirectory directory)
                            parent = directory;
                        else
                        {
                            var next = new VirtualDirectory(segment, file.LastModified);
                            parent.Add(next);
                            parent = next;
                        }
                    }
                    parent.Add(leaf);
                    if (god is not null)
                    {
                        if (autoLibrary)
                            itemRoots.Add(("iso", relative), WrapContentRoot(god.ContentRoot));
                        else if (content is null)
                            content = god.ContentRoot;
                        else
                            MergeContent(content, god.ContentRoot);
                    }
                    games.Add(new LibraryGame(relative, title, $"{iso.TitleId:X8}", $"{iso.MediaId:X8}",
                        iso.DiscNumber, iso.DiscCount, godOnly ? $"Content/{god!.PackageRelativePath}"
                            : $"Games/{virtualPath}/{(iso.IsOriginalXbox ? "default.xbe" : "default.xex")}",
                        god is null ? null : $"Content/{god.PackageRelativePath}")
                    {
                        Icon = iso.Icon, IsOriginalXbox = iso.IsOriginalXbox, SourceBytes = file.Length,
                        OriginalRegion = iso.OriginalRegion, OriginalRating = iso.OriginalRating,
                        Version = iso.Version, DiscMediaIds = iso.DiscMediaIds, ContentIdentity = god?.ContentIdentity
                    });
                    if (selectionOnly)
                        isoRoots.Add((relative, iso.Root));
                    virtualPaths.Add(virtualPath);
                    identities.Add(new LibraryIdentity(file.SourcePath, file.Length, file.LastModified.UtcTicks, virtualPath));
                    if (file.LastModified > lastModified)
                        lastModified = file.LastModified;
                    resources.Add(file);
                    file = null;
                    if (god is not null)
                    {
                        resources.Add(god);
                        god = null;
                    }
                }
                catch (Exception error) when (recursive &&
                    (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException))
                {
                    logger.LogWarning("Excluded ISO {Source}: {Reason}", relative, error.Message);
                    excluded.Add(new ExcludedIso(relative, error.Message));
                }
                finally
                {
                    try { god?.Dispose(); }
                    finally { file?.Dispose(); }
                }
            }
            if (importGod)
            {
                string godSource = Path.GetFullPath(godRoot!);
                if (!Directory.Exists(godSource))
                    throw new DirectoryNotFoundException($"GOD root does not exist: {godSource}");
                if ((File.GetAttributes(godSource) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("GOD root cannot be a symbolic link.");
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = false,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                var directories = Directory.EnumerateDirectories(godSource, "*", options)
                    .Where(path => Path.GetFileName(path).EndsWith(".data", StringComparison.OrdinalIgnoreCase))
                    .Order(StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal).ToArray();
                foreach (string directory in directories)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string relative = Path.GetRelativePath(godSource, directory).Replace(Path.DirectorySeparatorChar, '/');
                    ExistingGodPackage? package = null;
                    try
                    {
                        package = await ExistingGodPackage.OpenAsync(directory, cancellationToken);
                        ValidateCandidate(package.ContentRoot);
                        var display = selectionOnly
                            ? await PackageDisplayMetadata.ReadAsync(package.Files[0], cancellationToken) : null;
                        if (!autoLibrary && (content?.Find(package.PackageRelativePath) is not null ||
                            content?.Find(package.PackageRelativePath + ".data") is not null))
                            throw new InvalidDataException($"Duplicate GOD package path: Content/{package.PackageRelativePath}");
                        if (autoLibrary)
                            itemRoots.Add(("god", relative), WrapContentRoot(package.ContentRoot));
                        else if (content is null)
                            content = package.ContentRoot;
                        else
                            MergeContent(content, package.ContentRoot);
                        importedGod.Add(new ImportedGod(relative, $"Content/{package.PackageRelativePath}")
                            { Display = display, ContentIdentity = package.ContentIdentity,
                                SourceBytes = package.Files.Sum(part => part.Length) });
                        foreach (var file in package.Files)
                        {
                            godIdentities.Add(new LibraryIdentity(file.SourcePath, file.Length, file.LastModified.UtcTicks,
                                $"Content/{package.PackageRelativePath}/{file.Name}"));
                            if (file.LastModified > lastModified)
                                lastModified = file.LastModified;
                        }
                        resources.Add(package);
                        package = null;
                    }
                    catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        logger.LogWarning("Excluded GOD package {Source}: {Reason}", relative, error.Message);
                        excluded.Add(new ExcludedIso(relative, error.Message));
                    }
                    finally
                    {
                        package?.Dispose();
                    }
                }
                var dataDirectories = directories.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string path in Directory.EnumerateFiles(godSource, "*", options)
                    .Order(StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string relative = Path.GetRelativePath(godSource, path).Replace(Path.DirectorySeparatorChar, '/');
                    if (relative.Split('/').SkipLast(1).Any(part => part.EndsWith(".data", StringComparison.OrdinalIgnoreCase)) ||
                        dataDirectories.Contains(path + ".data"))
                        continue;
                    LocalVirtualFile? candidate = null;
                    try
                    {
                        candidate = new LocalVirtualFile(path);
                        if (candidate.Length < 4)
                            continue;
                        var metadata = new byte[(int)Math.Min(candidate.Length, 0x3ad)];
                        await candidate.ReadExactlyAsync(0, metadata, cancellationToken);
                        if (!ExistingGodPackage.HasPackageSignature(metadata))
                            continue;
                        if (metadata.Length < 0x3ad)
                            throw new InvalidDataException("Content package header is truncated.");
                        uint type = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x344));
                        if (type is 0x5000 or 0x7000)
                        {
                            const string reason = "GOD header has no matching .data directory.";
                            logger.LogWarning("Excluded GOD package {Source}: {Reason}", relative, reason);
                            excluded.Add(new ExcludedIso(relative, reason));
                            continue;
                        }
                        uint titleId = ValidateContentMetadata(metadata, candidate, type);
                        var display = selectionOnly
                            ? await PackageDisplayMetadata.ReadAsync(candidate, cancellationToken) : null;
                        string packagePath = $"0000000000000000/{titleId:X8}/{type:X8}/{candidate.Name}";
                        if (content?.Find(packagePath) is not null)
                            throw new InvalidDataException($"Duplicate content package path: Content/{packagePath}");
                        var packageRoot = CreateContentRoot(candidate, titleId, type);
                        ValidateCandidate(packageRoot);
                        if (content is null)
                            content = packageRoot;
                        else
                            MergeContent(content, packageRoot);
                        importedContent.Add(new ImportedContent(relative, $"Content/{packagePath}") { Display = display });
                        godIdentities.Add(new LibraryIdentity(candidate.SourcePath, candidate.Length,
                            candidate.LastModified.UtcTicks, $"Content/{packagePath}"));
                        if (candidate.LastModified > lastModified)
                            lastModified = candidate.LastModified;
                        resources.Add(candidate);
                        candidate = null;
                    }
                    catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        logger.LogWarning("Unable to inspect GOD source {Source}: {Reason}", relative, error.Message);
                        excluded.Add(new ExcludedIso(relative, $"Could not inspect GOD source: {error.Message}"));
                    }
                    finally
                    {
                        candidate?.Dispose();
                    }
                }
            }
            if (selectionOnly)
            {
                foreach (var (isoSource, isoTree) in isoRoots)
                {
                    var updates = isoTree.Children.Where(node =>
                        node.Name.StartsWith("title_update", StringComparison.OrdinalIgnoreCase) &&
                        node.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)).ToArray();
                    bool hasInstallerConfig = isoTree.Find("ExpansionInstaller.ini") is not null;
                    bool foundPackage = false, incomplete = updates.Length > 0 || hasInstallerConfig;
                    foreach (var node in updates)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string relative = $"{isoSource}!/{node.Name}";
                        try
                        {
                            if (node is not VirtualFile update || update.Length < 0x3ad)
                                throw new InvalidDataException("Title update is not a complete STFS package.");
                            var metadata = new byte[0x3ad];
                            await update.ReadExactlyAsync(0, metadata, cancellationToken);
                            uint type = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x344));
                            if (!ExistingGodPackage.HasPackageSignature(metadata) || type != 0x000b0000)
                                throw new InvalidDataException("Title update has an invalid signature or content type.");
                            uint titleId = ValidateContentMetadata(metadata, update, type);
                            uint mediaId = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x354));
                            uint baseVersion = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x35c));
                            ReportWarning(relative, $"Installer title update is not exposed: title {titleId:X8}, " +
                                $"media {mediaId:X8}, base version {baseVersion:X8}. Compatibility and USB recognition are unverified.");
                        }
                        catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException or NotSupportedException)
                        {
                            ReportWarning(relative, $"Unable to inspect installer title update; it is not exposed: {error.Message}");
                        }
                    }
                    if (hasInstallerConfig && updates.Length == 0)
                        ReportWarning($"{isoSource}!/ExpansionInstaller.ini",
                            "Installer configuration is not processed; the disc remains selectable.");
                    if (isoTree.Find("Content") is not VirtualDirectory isoContent)
                        continue;
                    var pending = new Stack<(VirtualDirectory Directory, string Path)>();
                    pending.Push((isoContent, "Content"));
                    while (pending.TryPop(out var entry))
                    {
                        foreach (var node in entry.Directory.Children)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            string relative = $"{isoSource}!/{entry.Path}/{node.Name}";
                            if (node is VirtualDirectory directory)
                            {
                                pending.Push((directory, $"{entry.Path}/{node.Name}"));
                                continue;
                            }
                            if (node is not VirtualFile candidate || candidate.Length < 4)
                            {
                                incomplete = true;
                                continue;
                            }
                            try
                            {
                                var metadata = new byte[(int)Math.Min(candidate.Length, 0x3ad)];
                                await candidate.ReadExactlyAsync(0, metadata, cancellationToken);
                                if (!ExistingGodPackage.HasPackageSignature(metadata))
                                {
                                    incomplete = true;
                                    continue;
                                }
                                if (metadata.Length < 0x3ad)
                                    throw new InvalidDataException("Content package header is truncated.");
                                uint type = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x344));
                                if (type != 2)
                                {
                                    incomplete = true;
                                    continue;
                                }
                                uint titleId = ValidateContentMetadata(metadata, candidate, type);
                                string packagePath = $"0000000000000000/{titleId:X8}/{type:X8}/{candidate.Name}";
                                if (content?.Find(packagePath) is not null)
                                    throw new InvalidDataException($"Duplicate content package path: Content/{packagePath}");
                                var display = await PackageDisplayMetadata.ReadAsync(candidate, cancellationToken);
                                var packageRoot = CreateContentRoot(candidate, titleId, type);
                                ValidateCandidate(packageRoot);
                                if (content is null) content = packageRoot;
                                else MergeContent(content, packageRoot);
                                importedContent.Add(new ImportedContent(relative, $"Content/{packagePath}") { Display = display });
                                foundPackage = true;
                            }
                            catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException or NotSupportedException)
                            {
                                incomplete = true;
                                ReportWarning(relative, $"Unable to expose ISO content: {error.Message}");
                            }
                        }
                    }
                    if (!autoLibrary && foundPackage && !incomplete && IsExplicitInstallDisc(isoSource))
                    {
                        int index = games.FindIndex(game => game.Source == isoSource);
                        if (index >= 0)
                            games[index] = games[index] with { ContentOnly = true };
                    }
                }
            }
            if (games.Count == 0 && importedGod.Count == 0 && importedContent.Count == 0)
                throw new InvalidDataException($"No supported ISO files or content packages could be exposed ({excluded.Count} excluded). See the startup warnings.");
            var root = new VirtualDirectory("", lastModified);
            var gameRoot = new VirtualDirectory("Games", lastModified);
            foreach (var child in tree.Children)
                gameRoot.Add(child);
            if (!godOnly)
                root.Add(gameRoot);
            if (content is not null)
                root.Add(content);
            var items = new List<LibraryItem>();
            for (var index = 0; index < games.Count; index++)
            {
                var game = games[index];
                var gamePath = game.LaunchPath[..game.LaunchPath.LastIndexOf('/')];
                var itemPaths = godOnly
                    ? new[] { game.GodPackage!, game.GodPackage + ".data" }
                    : game.GodPackage is null
                    ? new[] { gamePath }
                    : new[] { gamePath, game.GodPackage, game.GodPackage + ".data" };
                items.Add(new LibraryItem(game.Source, "iso", index, itemPaths,
                    itemRoots.GetValueOrDefault(("iso", game.Source))));
            }
            for (var index = 0; index < importedGod.Count; index++)
            {
                var package = importedGod[index];
                items.Add(new LibraryItem(package.Source, "god", index, [package.PackagePath, package.PackagePath + ".data"],
                    itemRoots.GetValueOrDefault(("god", package.Source))));
            }
            for (var index = 0; index < importedContent.Count; index++)
            {
                var package = importedContent[index];
                items.Add(new LibraryItem(package.Source, "content", index, [package.PackagePath]));
            }
            var volumes = selectionOnly
                ? new[] { new LibraryVolume(LibraryCapacity.Project(root, []), []) }
                : LibraryCapacity.Split(root, items, maximumDiskBytes, sectorBytes: sectorBytes);
            string identity = selectionOnly
                ? JsonSerializer.Serialize(new
                {
                    Layout = includeGod ? "library-v10-god-selection" : "library-v9-selection", includeGod, isoMetadataLayout,
                    Sources = identities, GodSources = godIdentities,
                    ContentPaths = importedContent.Select(package => new { package.Source, package.PackagePath }),
                    Directories = GetDirectoryIdentities(root)
                })
                : JsonSerializer.Serialize(new
                {
                    Layout = includeGod ? "library-v6-god" : "library-v5-volumes", includeGod, isoMetadataLayout,
                    Sources = identities, GodSources = godIdentities,
                    Volumes = volumes.Select(volume => new
                    {
                        Items = volume.Items.Select(item => new { item.Source, item.Kind, item.Paths }),
                        Directories = GetDirectoryIdentities(volume.Root)
                    })
                });
            if (autoLibrary)
                identity = JsonSerializer.Serialize(new { Layout = "auto-god-v4-named-installers", sectorBytes, Library = identity });
            else if (godOnly || sectorBytes != Fat32Disk.SectorSize)
                identity = JsonSerializer.Serialize(new { Layout = "god-test-v1", godOnly, sectorBytes, Library = identity });
            string snapshot = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))
                .ToLowerInvariant()[..24];
            var volumeInfo = volumes.Select(volume => new LibraryVolumeInfo(volume.Root,
                volume.Items.Where(item => item.Kind == "iso").Select(item => games[item.Index]).ToArray(),
                volume.Items.Where(item => item.Kind == "god").Select(item => importedGod[item.Index]).ToArray(),
                volume.Items.Where(item => item.Kind == "content").Select(item => importedContent[item.Index]).ToArray())).ToArray();
            var library = new IsoLibrary(volumeInfo, games.ToArray(), excluded.ToArray(), warnings.ToArray(),
                importedGod.ToArray(), importedContent.ToArray(), snapshot, single, resources, root,
                items.ToArray(), selectionOnly, autoLibrary, godOnly, sectorBytes);
            published = true;
            return library;

            void ReportWarning(string relative, string reason)
            {
                logger.LogWarning("ISO {Source}: {Reason}", relative, reason);
                warnings.Add(new LibraryWarning(relative, reason));
            }
        }
        finally
        {
            if (!published)
                DisposeResources(resources);
        }
    }

    private static SelectableGame[] BuildCatalog(LibraryItem[] items, LibraryGame[] games,
        ImportedGod[] godPackages, ImportedContent[] contentPackages)
    {
        var catalog = new List<SelectableGame>();
        foreach (var item in items)
        {
            string title;
            string titleId;
            string platform = "Xbox 360";
            string? mediaId = null;
            byte discNumber = 0, discCount = 0;
            long? sourceBytes = null;
            string? region = null, rating = null;
            uint version = 0;
            uint[] discMediaIds = [];
            bool contentOnly = false;
            string? contentIdentity = null;
            PackageDisplayMetadata? display = null;
            byte[]? icon = null;
            if (item.Kind == "iso")
            {
                var game = games[item.Index];
                title = game.Title;
                titleId = game.TitleId;
                platform = game.IsOriginalXbox ? "Original Xbox" : "Xbox 360";
                mediaId = game.MediaId == "00000000" ? null : game.MediaId;
                discNumber = game.DiscNumber;
                discCount = game.DiscCount;
                sourceBytes = game.SourceBytes;
                icon = game.Icon;
                version = game.Version;
                discMediaIds = game.DiscMediaIds;
                contentOnly = game.ContentOnly;
                contentIdentity = game.ContentIdentity;
                if (game.OriginalRegion is > 0)
                {
                    var names = new List<string>();
                    if ((game.OriginalRegion.Value & 1) != 0) names.Add("NTSC-U");
                    if ((game.OriginalRegion.Value & 2) != 0) names.Add("NTSC-J");
                    if ((game.OriginalRegion.Value & 4) != 0) names.Add("PAL");
                    region = names.Count > 0 ? string.Join(", ", names) : $"0x{game.OriginalRegion:X8}";
                }
                rating = game.OriginalRating switch
                {
                    1 => "AO", 2 => "M", 3 => "T", 4 => "E", 5 => "K-A", 6 => "EC", _ => null
                };
            }
            else if (item.Kind == "god")
            {
                var parts = godPackages[item.Index].PackagePath.Split('/');
                titleId = parts[2];
                if (parts[3] == "00005000") platform = "Original Xbox";
                display = godPackages[item.Index].Display;
                contentIdentity = godPackages[item.Index].ContentIdentity;
                sourceBytes = godPackages[item.Index].SourceBytes;
                title = display?.Name ?? Path.GetFileName(item.Source.TrimEnd('/'));
            }
            else
            {
                var parts = contentPackages[item.Index].PackagePath.Split('/');
                if (parts[3] is not ("000D0000" or "00004000"))
                    continue;
                titleId = parts[2];
                display = contentPackages[item.Index].Display;
                title = display?.Name ?? Path.GetFileName(item.Source.TrimEnd('/'));
            }
            if (display is not null)
            {
                mediaId = display.MediaId == "00000000" ? null : display.MediaId;
                discNumber = display.DiscNumber;
                discCount = display.DiscCount;
                icon = display.Icon;
                version = display.Version;
            }
            string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{item.Kind}\0{item.Source}")))
                .ToLowerInvariant()[..24];
            var availableContent = titleId == "00000000" ? [] : contentPackages
                .Where(package =>
                {
                    var parts = package.PackagePath.Split('/');
                    return string.Equals(parts[2], titleId, StringComparison.OrdinalIgnoreCase) &&
                        parts[3] is not ("000D0000" or "00004000");
                })
                .Select(package => new AvailableContent(package.Display?.Name ?? Path.GetFileName(package.PackagePath),
                    package.Source, package.PackagePath)).ToArray();
            catalog.Add(new SelectableGame(id, title, titleId, item.Kind, item.Source, platform,
                mediaId, discNumber, discCount, sourceBytes, display?.Publisher, display?.Description, region, rating)
                { Icon = icon, AvailableContent = availableContent, Version = version,
                    DiscMediaIds = discMediaIds, ContentOnly = contentOnly, ContentIdentity = contentIdentity });
        }

        if (catalog.Select(game => game.Id).Distinct(StringComparer.Ordinal).Count() != catalog.Count)
            throw new InvalidDataException("Selectable library contains duplicate game identifiers.");
        return catalog.ToArray();
    }

    private static bool IsExplicitInstallDisc(string source) =>
        source.Contains("install disc", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("installation disc", StringComparison.OrdinalIgnoreCase);

    private static string MakeInstallerTitle(string source, out bool truncated)
    {
        string title = Path.GetFileNameWithoutExtension(source);
        title = Regex.Replace(title,
            @"\s+-\s+(?:Add-On\s+)?(?:Content\s+)?(?:Installation|Install)\s+Disc(?=\))", "",
            RegexOptions.IgnoreCase);
        title = Regex.Replace(title, @"\s*\(([^()]*)\)", match =>
        {
            string[] parts = match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries);
            return parts.All(part => part is "USA" or "Europe" or "Australia" or "World" or "Japan" or
                "En" or "Ja" or "Fr" or "De" or "Es" or "It" or "Nl" or "Pt" or "Sv" or "No" or
                "Pl" or "Ru" or "Cs" or "Hu" or "Zh" or "Ko") ||
                parts.Length == 1 && parts[0] is "Install Disc" or "Installation Disc" or
                    "Content Install Disc" or "DLC Installer" or "Add-On Disc" or "Add-On Content Disc"
                ? "" : match.Value;
        });
        title = Regex.Replace(title, @"\s+-\s+Game Add-On Pack\s+-\s+", " - ", RegexOptions.IgnoreCase);
        title = Regex.Replace(title, @"\s+-\s+Bonus Content Disc$", " - Bonus", RegexOptions.IgnoreCase);
        title = Regex.Replace(title, @"^(.+?) Triple Pack \(\1(?: - ([^)]+))?\)$",
            match => match.Groups[1].Value + " Triple Pack" +
                (match.Groups[2].Success ? " - " + match.Groups[2].Value : ""));
        const string suffix = " [Installer]";
        int maxPrefix = GodPackage.MaxTitleCodeUnits - suffix.Length;
        title = title.Trim();
        truncated = title.Length > maxPrefix;
        if (truncated)
        {
            maxPrefix -= 3;
            if (char.IsHighSurrogate(title[maxPrefix - 1]) && char.IsLowSurrogate(title[maxPrefix]))
                maxPrefix--;
            title = title[..maxPrefix].TrimEnd() + "...";
        }
        return title + suffix;
    }

    public bool IsAutomaticallyIncluded(string versionId) =>
        AutoLibrary && versionPaths.ContainsKey(versionId) && !conflictingVersions.Contains(versionId);

    public string[] ResolveSelection(IReadOnlyCollection<string> selectedIds)
    {
        if (!SelectionOnly)
            throw new InvalidOperationException("Game selection requires selection-only mode.");
        var selected = selectedIds.ToHashSet(StringComparer.Ordinal);
        var known = Catalog.Where(game => !AutoLibrary || !game.ContentOnly)
            .Select(game => game.Id).ToHashSet(StringComparer.Ordinal);
        if (selected.Count != selectedIds.Count || selected.Any(id => !known.Contains(id)))
            throw new ArgumentException("Selection contains duplicate or unknown game identifiers.");
        foreach (var group in GameGroups)
        {
            var versions = group.Versions.Where(version => version.Discs.Any(disc => selected.Contains(disc.Id))).ToArray();
            if (!AutoLibrary && versions.Length > 1)
                throw new ArgumentException($"Select only one version of {group.Title}.");
            foreach (var version in group.Versions)
                if (versions.Contains(version) || IsAutomaticallyIncluded(version.Id))
                    selected.UnionWith(version.Discs.Select(disc => disc.Id));
        }
        if (AutoLibrary)
        {
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var version in GameGroups.SelectMany(group => group.Versions)
                .Where(version => version.Discs.Any(disc => selected.Contains(disc.Id))))
                foreach (var (path, source) in versionPaths[version.Id])
                {
                    if (paths.TryGetValue(path, out var existing))
                        throw new ArgumentException($"Conflicting package path {path}: {existing} and {source}. Select only one.");
                    paths.Add(path, source);
                }
        }
        return selected.Order(StringComparer.Ordinal).ToArray();
    }

    public VirtualDirectory ProjectSelection(IReadOnlyCollection<string> selectedIds) =>
        LibraryCapacity.Project(fullRoot, SelectItems(selectedIds));

    private LibraryItem[] SelectItems(IReadOnlyCollection<string> selectedIds)
    {
        var selected = ResolveSelection(selectedIds).ToHashSet(StringComparer.Ordinal);
        var chosenGames = Catalog.Where(game => selected.Contains(game.Id)).ToArray();
        var chosenKeys = chosenGames.Select(game => (game.Kind, game.Source)).ToHashSet();
        var gameKeys = Catalog.Select(game => (game.Kind, game.Source)).ToHashSet();
        var titleIds = chosenGames.Select(game => game.TitleId).Where(id => id != "00000000")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedItems = items.Where(item => chosenKeys.Contains((item.Kind, item.Source)) ||
            (item.Kind == "content" && !gameKeys.Contains((item.Kind, item.Source)) &&
             titleIds.Contains(ContentPackages[item.Index].PackagePath.Split('/')[2])));
        return selectedItems.ToArray();
    }

    private static VirtualDirectory WrapContentRoot(VirtualDirectory content)
    {
        var root = new VirtualDirectory("", content.LastModified);
        root.Add(content);
        return root;
    }

    private static string MakeTitleComponent(string title)
    {
        var result = new StringBuilder();
        foreach (var rune in title.EnumerateRunes())
        {
            if (result.Length + rune.Utf16SequenceLength > 160)
                break;
            bool invalid = Rune.IsControl(rune) || rune.Value is 0xFFFE or 0xFFFF ||
                (rune.IsBmp && "\"*/:<>?\\|".Contains((char)rune.Value));
            result.Append(invalid ? "_" : rune.ToString());
        }
        string value = result.ToString().Trim().TrimEnd(' ', '.');
        return value.Length == 0 ? "Untitled" : value;
    }

    private static uint ValidateContentMetadata(byte[] metadata, VirtualFile candidate, uint type)
    {
        uint headerSize = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x340));
        uint titleId = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x360));
        uint descriptorType = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x3a9));
        if (headerSize < metadata.Length || headerSize > candidate.Length ||
            titleId == 0 || type == 0 || metadata[0x379] != 0x24 || descriptorType != 0)
            throw new InvalidDataException("Content package has invalid or unsupported STFS metadata.");
        return titleId;
    }

    private static VirtualDirectory CreateContentRoot(VirtualFile candidate, uint titleId, uint type)
    {
        var root = new VirtualDirectory("Content", candidate.LastModified);
        var users = new VirtualDirectory("0000000000000000", candidate.LastModified);
        var title = new VirtualDirectory($"{titleId:X8}", candidate.LastModified);
        var contentType = new VirtualDirectory($"{type:X8}", candidate.LastModified);
        root.Add(users);
        users.Add(title);
        title.Add(contentType);
        contentType.Add(candidate);
        return root;
    }

    private static void ValidateCandidate(VirtualDirectory candidate)
    {
        try
        {
            _ = new Fat32Disk(candidate);
        }
        catch (Fat32CapacityException)
        {
            // Capacity is handled for the ordered library as a whole.
        }
    }

    private static void MergeContent(VirtualDirectory destination, VirtualDirectory source)
    {
        foreach (var child in source.Children)
        {
            if (child is VirtualDirectory directory && destination.Find(child.Name) is VirtualDirectory existing)
                MergeContent(existing, directory);
            else
                destination.Add(child);
        }

    }

    private static List<DirectoryIdentity> GetDirectoryIdentities(VirtualDirectory root)
    {
        var identities = new List<DirectoryIdentity>();
        var pending = new Stack<(VirtualDirectory Directory, string Path)>();
        pending.Push((root, ""));
        while (pending.TryPop(out var entry))
        {
            identities.Add(new DirectoryIdentity(entry.Path, entry.Directory.LastModified.UtcTicks));
            foreach (var child in entry.Directory.Children.OfType<VirtualDirectory>())
                pending.Push((child, entry.Path.Length == 0 ? child.Name : $"{entry.Path}/{child.Name}"));
        }
        return identities.OrderBy(identity => identity.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(identity => identity.Path, StringComparer.Ordinal).ToList();
    }

    private static void DisposeResources(List<IDisposable> resources)
    {
        for (int index = resources.Count - 1; index >= 0; index--)
            resources[index].Dispose();
        resources.Clear();
    }

    public void Dispose() => DisposeResources(resources);

    private sealed record LibraryIdentity(string SourcePath, long Length, long Modified, string VirtualPath);
    private sealed record DirectoryIdentity(string Path, long Modified);
}
