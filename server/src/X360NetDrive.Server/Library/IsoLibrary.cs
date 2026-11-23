using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using X360NetDrive.Server.Fat;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Iso;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

public sealed record LibraryGame(string Source, string Title, string TitleId, string MediaId,
    byte DiscNumber, byte DiscCount, string LaunchPath, string? GodPackage);

public sealed record ExcludedIso(string Source, string Reason);
public sealed record LibraryWarning(string Source, string Reason);
public sealed record ImportedGod(string Source, string PackagePath);
public sealed record ImportedContent(string Source, string PackagePath);

public sealed class IsoLibrary : IDisposable
{
    private readonly List<IDisposable> resources;
    public VirtualDirectory Root { get; }
    public IReadOnlyList<LibraryGame> Games { get; }
    public IReadOnlyList<ExcludedIso> Excluded { get; }
    public IReadOnlyList<LibraryWarning> Warnings { get; }
    public IReadOnlyList<ImportedGod> GodPackages { get; }
    public IReadOnlyList<ImportedContent> ContentPackages { get; }
    public string Snapshot { get; }
    public bool IsSingleIso { get; }

    private IsoLibrary(VirtualDirectory root, LibraryGame[] games, ExcludedIso[] excluded,
        LibraryWarning[] warnings, ImportedGod[] godPackages, ImportedContent[] contentPackages,
        string snapshot, bool isSingleIso, List<IDisposable> resources)
    {
        Root = root;
        Games = games;
        Excluded = excluded;
        Warnings = warnings;
        GodPackages = godPackages;
        ContentPackages = contentPackages;
        Snapshot = snapshot;
        IsSingleIso = isSingleIso;
        this.resources = resources;
    }

    public static async Task<IsoLibrary> OpenAsync(string? isoPath, string? isoRoot,
        string? titleName, bool includeGod, string cacheDirectory, ILogger logger,
        CancellationToken cancellationToken = default, bool isoMetadataLayout = true, string? godRoot = null)
    {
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
            var godIdentities = new List<LibraryIdentity>();
            var gameResources = new List<IDisposable[]>();
            var godResources = new List<IDisposable>();
            var contentResources = new List<IDisposable>();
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
                    var iso = await IsoImage.OpenAsync(file, cancellationToken, readTitle: isoMetadataLayout);
                    string title = titleName ?? (isoMetadataLayout || iso.IsOriginalXbox ? iso.DisplayTitle : null)
                        ?? Path.GetFileNameWithoutExtension(path);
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
                    ValidateCandidate(candidate);
                    if (includeGod && iso.IsOriginalXbox)
                        ReportWarning(relative, "GOD projection is not supported for original Xbox ISOs.");
                    if (includeGod && !iso.IsOriginalXbox)
                    {
                        god = await GodPackage.CreateAsync(iso.Partition, title, iso.TitleId, iso.MediaId,
                            cacheDirectory, version: iso.Version, baseVersion: iso.BaseVersion,
                            discNumber: iso.DiscNumber, discCount: iso.DiscCount,
                            platform: iso.Platform, executableType: iso.ExecutableType,
                            cancellationToken: cancellationToken);
                        if (content?.Find(god.PackageRelativePath) is not null ||
                            content?.Find(god.PackageRelativePath + ".data") is not null)
                        {
                            string reason = $"Duplicate GOD package path: Content/{god.PackageRelativePath}";
                            if (!isoMetadataLayout)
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
                        if (content is null)
                            content = god.ContentRoot;
                        else
                            MergeContent(content, god.ContentRoot);
                    }
                    games.Add(new LibraryGame(relative, title, $"{iso.TitleId:X8}", $"{iso.MediaId:X8}",
                        iso.DiscNumber, iso.DiscCount, $"Games/{virtualPath}/{(iso.IsOriginalXbox ? "default.xbe" : "default.xex")}",
                        god is null ? null : $"Content/{god.PackageRelativePath}"));
                    virtualPaths.Add(virtualPath);
                    identities.Add(new LibraryIdentity(file.SourcePath, file.Length, file.LastModified.UtcTicks, virtualPath));
                    if (file.LastModified > lastModified)
                        lastModified = file.LastModified;
                    gameResources.Add(god is null ? [file] : [file, god]);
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
                        if (content?.Find(package.PackageRelativePath) is not null ||
                            content?.Find(package.PackageRelativePath + ".data") is not null)
                            throw new InvalidDataException($"Duplicate GOD package path: Content/{package.PackageRelativePath}");
                        if (content is null)
                            content = package.ContentRoot;
                        else
                            MergeContent(content, package.ContentRoot);
                        importedGod.Add(new ImportedGod(relative, $"Content/{package.PackageRelativePath}"));
                        foreach (var file in package.Files)
                        {
                            godIdentities.Add(new LibraryIdentity(file.SourcePath, file.Length, file.LastModified.UtcTicks,
                                $"Content/{package.PackageRelativePath}/{file.Name}"));
                            if (file.LastModified > lastModified)
                                lastModified = file.LastModified;
                        }
                        godResources.Add(package);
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
                        uint headerSize = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x340));
                        uint titleId = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x360));
                        uint descriptorType = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(0x3a9));
                        if (headerSize < metadata.Length || headerSize > candidate.Length ||
                            titleId == 0 || type == 0 || metadata[0x379] != 0x24 || descriptorType != 0)
                            throw new InvalidDataException("Content package has invalid or unsupported STFS metadata.");
                        string packagePath = $"0000000000000000/{titleId:X8}/{type:X8}/{candidate.Name}";
                        if (content?.Find(packagePath) is not null)
                            throw new InvalidDataException($"Duplicate content package path: Content/{packagePath}");
                        var packageRoot = new VirtualDirectory("Content", candidate.LastModified);
                        var users = new VirtualDirectory("0000000000000000", candidate.LastModified);
                        var title = new VirtualDirectory($"{titleId:X8}", candidate.LastModified);
                        var contentType = new VirtualDirectory($"{type:X8}", candidate.LastModified);
                        packageRoot.Add(users);
                        users.Add(title);
                        title.Add(contentType);
                        contentType.Add(candidate);
                        ValidateCandidate(packageRoot);
                        if (content is null)
                            content = packageRoot;
                        else
                            MergeContent(content, packageRoot);
                        importedContent.Add(new ImportedContent(relative, $"Content/{packagePath}"));
                        godIdentities.Add(new LibraryIdentity(candidate.SourcePath, candidate.Length,
                            candidate.LastModified.UtcTicks, $"Content/{packagePath}"));
                        if (candidate.LastModified > lastModified)
                            lastModified = candidate.LastModified;
                        contentResources.Add(candidate);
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
            if (games.Count == 0 && importedGod.Count == 0 && importedContent.Count == 0)
                throw new InvalidDataException($"No supported ISO files or content packages could be exposed ({excluded.Count} excluded). See the startup warnings.");
            var root = new VirtualDirectory("", lastModified);
            var gameRoot = new VirtualDirectory("Games", lastModified);
            foreach (var child in tree.Children)
                gameRoot.Add(child);
            root.Add(gameRoot);
            if (content is not null)
                root.Add(content);
            var items = new List<LibraryItem>();
            for (var index = 0; index < games.Count; index++)
            {
                var game = games[index];
                var gamePath = game.LaunchPath[..game.LaunchPath.LastIndexOf('/')];
                var itemPaths = game.GodPackage is null
                    ? new[] { gamePath }
                    : new[] { gamePath, game.GodPackage, game.GodPackage + ".data" };
                items.Add(new LibraryItem(game.Source, "iso", index, itemPaths));
            }
            for (var index = 0; index < importedGod.Count; index++)
            {
                var package = importedGod[index];
                items.Add(new LibraryItem(package.Source, "god", index, [package.PackagePath, package.PackagePath + ".data"]));
            }
            for (var index = 0; index < importedContent.Count; index++)
            {
                var package = importedContent[index];
                items.Add(new LibraryItem(package.Source, "content", index, [package.PackagePath]));
            }
            var selection = LibraryCapacity.Select(root, items, Fat32Disk.MaximumDiskBytes);
            if (selection.IncludedCount < selection.OrderedItems.Length)
            {
                if (selection.IncludedCount == 0)
                    throw new InvalidDataException("The first library item exceeds the 512-byte-sector disk capacity; no items can be exposed.");
                var included = selection.OrderedItems.Take(selection.IncludedCount).ToArray();
                var includedGames = included.Where(item => item.Kind == "iso").Select(item => item.Index).ToHashSet();
                var includedGod = included.Where(item => item.Kind == "god").Select(item => item.Index).ToHashSet();
                var includedContent = included.Where(item => item.Kind == "content").Select(item => item.Index).ToHashSet();
                foreach (var item in selection.OrderedItems.Skip(selection.IncludedCount))
                {
                    const string reason = "Skipped after the library reached the 512-byte-sector disk capacity.";
                    logger.LogWarning("Excluded {Source}: {Reason}", item.Source, reason);
                    excluded.Add(new ExcludedIso(item.Source, reason));
                }
                var retained = new HashSet<IDisposable>(ReferenceEqualityComparer.Instance);
                foreach (var index in includedGames)
                    foreach (var resource in gameResources[index])
                        retained.Add(resource);
                foreach (var index in includedGod)
                    retained.Add(godResources[index]);
                foreach (var index in includedContent)
                    retained.Add(contentResources[index]);
                for (var index = resources.Count - 1; index >= 0; index--)
                {
                    if (retained.Contains(resources[index]))
                        continue;
                    resources[index].Dispose();
                    resources.RemoveAt(index);
                }
                games = games.Where((_, index) => includedGames.Contains(index)).ToList();
                identities = identities.Where((_, index) => includedGames.Contains(index)).ToList();
                importedGod = importedGod.Where((_, index) => includedGod.Contains(index)).ToList();
                importedContent = importedContent.Where((_, index) => includedContent.Contains(index)).ToList();
                var godPrefixes = importedGod.Select(package => package.PackagePath + "/").ToArray();
                var contentPaths = importedContent.Select(package => package.PackagePath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                godIdentities.RemoveAll(identity => !contentPaths.Contains(identity.VirtualPath) &&
                    !godPrefixes.Any(prefix => identity.VirtualPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
                root = selection.Root;
            }
            var directoryIdentities = GetDirectoryIdentities(root);
            string identity = JsonSerializer.Serialize(new
            {
                Layout = "library-v4-512", includeGod, isoMetadataLayout,
                Sources = identities, GodSources = godIdentities, Directories = directoryIdentities
            });
            string snapshot = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))
                .ToLowerInvariant()[..24];
            var library = new IsoLibrary(root, games.ToArray(), excluded.ToArray(), warnings.ToArray(),
                importedGod.ToArray(), importedContent.ToArray(), snapshot, single, resources);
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
