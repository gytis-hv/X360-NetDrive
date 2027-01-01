using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.God;

/// <summary>
/// Where the SVOD hash index lives and how it is built. The cache directory must be outside the
/// repository and have space for roughly one 4 KiB hash table per 0xcc payload blocks, plus one per part.
/// </summary>
public sealed record SvodIndexOptions(string CacheDirectory)
{
    /// <summary>
    /// Identifies the payload. With a key the index is kept and reused by later runs; without one it is
    /// removed when the package is disposed.
    /// </summary>
    public string? CacheKey { get; init; }

    /// <summary>
    /// A caller-owned file with the same bytes as the partition, read only while the index is built
    /// (typically a handle opened for sequential access).
    /// </summary>
    public VirtualFile? ScanPartition { get; init; }

    /// <summary>Opens a caller-supplied scan partition only when a new index must be built.</summary>
    internal Func<(VirtualFile Partition, IDisposable Owner)>? OpenScanPartition { get; init; }

    /// <summary>
    /// Held while an index is built (not while a saved one is loaded), so callers can keep
    /// bandwidth-bound scans from running side by side.
    /// </summary>
    public SemaphoreSlim? BuildGate { get; init; }

    /// <summary>
    /// For profiling a scan without reading the image. When set and no saved index exists, nothing is scanned:
    /// the package gets a placeholder index whose master hash is derived from this key (equal keys give equal
    /// identities), and it must not be read from.
    /// </summary>
    public string? PlaceholderKey { get; init; }

    /// <summary>Told when an index has to be built and how far the scan has come.</summary>
    internal IIndexBuildObserver? Observer { get; init; }
}

/// <summary>Follows the building of one hash index: queued for the build gate, started, scanned in pieces, ended.</summary>
internal interface IIndexBuildObserver
{
    /// <summary>No saved index exists: the partition of <paramref name="bytes"/> bytes will be read once the gate allows.</summary>
    void Queued(long bytes);

    /// <summary>The gate allowed it and reading began.</summary>
    void Started();

    /// <summary>Another <paramref name="bytes"/> bytes were read.</summary>
    void Scanned(long bytes);

    /// <summary>Over: the index was built, or it was not (another source saved it first, or the build failed).</summary>
    void Ended(bool completed);
}

/// <summary>Where a package's hash index came from.</summary>
internal enum IndexOrigin
{
    /// <summary>A saved index was found.</summary>
    Saved,
    /// <summary>The partition was read in full and hashed.</summary>
    Built,
    /// <summary>Nothing was read; see <see cref="SvodIndexOptions.PlaceholderKey"/>.</summary>
    Placeholder
}

/// <summary>How a package got its index and what that cost: time spent waiting for the build gate, and scanning.</summary>
internal readonly record struct IndexBuildInfo(IndexOrigin Origin, TimeSpan GateWait, TimeSpan Scan, long BytesScanned);

/// <summary>
/// An unsigned SVOD content tree. It is not a Microsoft-signed or licensed
/// Games on Demand package and cannot be authenticated by a stock console.
/// The source and cache must remain unchanged and available while it is used.
/// </summary>
public sealed class GodPackage : IDisposable
{
    public const int MaxTitleCodeUnits = 63;
    private const int XdvdfsDescriptorOffset = 0x10000;
    private const int SectorBytes = 0x800;
    private static readonly byte[] XdvdfsMagic = "MICROSOFT*XBOX*MEDIA"u8.ToArray();

    private readonly bool keepCache;
    private readonly SvodIndexFile index;
    private readonly object disposalLock = new();
    private bool disposed;

    public VirtualDirectory ContentRoot { get; }
    public string PackageRelativePath { get; }
    public string ContentIdentity { get; }

    /// <summary>The hash index file backing this package.</summary>
    internal string IndexPath { get; }

    /// <summary>How the index was obtained.</summary>
    internal IndexBuildInfo Build { get; }

    /// <summary>No signing or license generation is performed.</summary>
    public bool IsSigned => false;

    private GodPackage(VirtualDirectory contentRoot, string packageRelativePath, string indexPath,
        string contentIdentity, bool keepCache, SvodIndexFile index, IndexBuildInfo build)
    {
        ContentRoot = contentRoot;
        PackageRelativePath = packageRelativePath;
        IndexPath = indexPath;
        Build = build;
        ContentIdentity = contentIdentity;
        this.keepCache = keepCache;
        this.index = index;
    }

    /// <summary>Removes ephemeral caches after reads stop; persistent caches and the caller-owned source remain.</summary>
    public void Dispose()
    {
        lock (disposalLock)
        {
            if (disposed)
                return;
            index.Dispose();
            if (!keepCache)
                File.Delete(IndexPath);
            disposed = true;
        }
    }

    /// <summary>
    /// Builds the hash index by scanning the complete partition; payload bytes remain in the supplied
    /// virtual file. A saved persistent index is reused without scanning; its checksum is verified when
    /// it is first read. A saved index that turns out to be damaged is removed and built again.
    /// </summary>
    public static async Task<GodPackage> CreateAsync(VirtualFile isoPartition, GodMetadata metadata,
        SvodIndexOptions index, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isoPartition);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadata.Title);
        ArgumentException.ThrowIfNullOrWhiteSpace(index.CacheDirectory);
        if (metadata.Title.Contains('\0'))
            throw new ArgumentException("Title cannot contain a null character.", nameof(metadata));
        if ((metadata.DiscNumber == 0) != (metadata.DiscCount == 0) || metadata.DiscNumber > metadata.DiscCount)
            throw new ArgumentOutOfRangeException(nameof(metadata), "Invalid disc number or count.");
        if (isoPartition.Length < 0x10800 || isoPartition.Length % SectorBytes != 0)
            throw new InvalidDataException("The game partition must contain whole 2048-byte sectors.");
        if (index.ScanPartition is not null && index.ScanPartition.Length != isoPartition.Length)
            throw new ArgumentException("The scan partition must match the game partition length.", nameof(index));
        await ValidateXdvdfsAsync(isoPartition, cancellationToken);
        var geometry = SvodGeometry.For(isoPartition.Length);
        var info = metadata with { Title = TruncateTitle(metadata.Title) };

        Directory.CreateDirectory(index.CacheDirectory);
        string directory = Path.GetFullPath(index.CacheDirectory);
        string? persistentPath = PersistentPath(directory, index.CacheKey);
        if (persistentPath is not null &&
            await TryLoadAsync(isoPartition, info, geometry, persistentPath, default, cancellationToken) is { } saved)
            return saved;

        string cachePath = Path.Combine(directory, $"svod-{Guid.NewGuid():N}.hashes");
        if (index.PlaceholderKey is not null)
        {
            // The file is never created, and removing it with the package is harmless.
            byte[] placeholder = SHA1.HashData(Encoding.UTF8.GetBytes(index.PlaceholderKey));
            return CreatePackage(isoPartition, info, geometry, placeholder, cachePath, persistent: false,
                build: new IndexBuildInfo(IndexOrigin.Placeholder, TimeSpan.Zero, TimeSpan.Zero, 0));
        }
        var observer = index.Observer;
        observer?.Queued(isoPartition.Length);
        var waiting = Stopwatch.StartNew();
        try
        {
            if (index.BuildGate is not null)
                await index.BuildGate.WaitAsync(cancellationToken);
        }
        catch
        {
            observer?.Ended(false);
            throw;
        }
        var gateWait = waiting.Elapsed;
        bool completed = false;
        try
        {
            // Another source with the same payload may have saved this index while we waited for the gate.
            if (persistentPath is not null &&
                await TryLoadAsync(isoPartition, info, geometry, persistentPath, gateWait, cancellationToken) is { } built)
                return built;
            observer?.Started();
            var scanning = Stopwatch.StartNew();
            var opened = index.OpenScanPartition?.Invoke();
            byte[] master;
            using (opened?.Owner)
            {
                var scanPartition = opened?.Partition ?? index.ScanPartition ?? isoPartition;
                if (scanPartition.Length != isoPartition.Length)
                    throw new ArgumentException("The scan partition must match the game partition length.", nameof(index));
                master = await SvodHashIndex.BuildAsync(scanPartition, isoPartition.Length,
                    geometry, cachePath, appendChecksum: persistentPath is not null, cancellationToken, observer is null ? null : observer.Scanned);
            }
            completed = true;
            var scanned = new IndexBuildInfo(IndexOrigin.Built, gateWait, scanning.Elapsed, isoPartition.Length);
            if (persistentPath is not null && !await PublishAsync(cachePath, persistentPath, cancellationToken))
            {
                // Another server sharing this cache saved the same index while this one was scanning.
                if (await TryLoadAsync(isoPartition, info, geometry, persistentPath, gateWait, cancellationToken) is { } theirs)
                {
                    SvodHashIndex.TryDelete(cachePath);
                    return theirs;
                }
                File.Move(cachePath, persistentPath, overwrite: true);
            }
            return CreatePackage(isoPartition, info, geometry, master, persistentPath ?? cachePath,
                persistent: persistentPath is not null, build: scanned);
        }
        catch
        {
            SvodHashIndex.TryDelete(cachePath);
            throw;
        }
        finally
        {
            index.BuildGate?.Release();
            observer?.Ended(completed);
        }
    }

    private static string? PersistentPath(string directory, string? cacheKey) =>
        cacheKey is null ? null : Path.Combine(directory,
            $"svod-v1-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey)))}.hashes");

    /// <summary>
    /// Moves a finished index to its saved name, or returns false when an index is already saved there.
    /// On Windows a virus scanner or indexer can hold a file that was just written for a moment, so a
    /// refused move is retried briefly before the scan is given up.
    /// </summary>
    private static async Task<bool> PublishAsync(string cachePath, string persistentPath, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(cachePath, persistentPath);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (File.Exists(persistentPath))
                    return false;
                if (attempt == 4)
                    throw;
                await Task.Delay(100 * (attempt + 1), cancellationToken);
            }
        }
    }

    private static async Task<GodPackage?> TryLoadAsync(VirtualFile isoPartition, GodMetadata info,
        SvodGeometry geometry, string persistentPath, TimeSpan gateWait, CancellationToken cancellationToken)
    {
        if (!File.Exists(persistentPath))
            return null;
        byte[] savedMaster;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                savedMaster = await SvodHashIndex.LoadAsync(persistentPath, geometry, cancellationToken);
                break;
            }
            catch (InvalidDataException)
            {
                // Not a whole index: discard it and scan the image again.
                SvodHashIndex.TryDelete(persistentPath);
                return null;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return null; // Removed since it was looked for.
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && attempt < 4)
            {
                // The index is looked for before waiting for the gate, so an image saved at the same moment by another
                // (one with the same content) may be just moved into place and still held by a virus scanner or indexer.
                await Task.Delay(100 * (attempt + 1), cancellationToken);
            }
        }
        return CreatePackage(isoPartition, info, geometry, savedMaster, persistentPath, persistent: true,
            build: new IndexBuildInfo(IndexOrigin.Saved, gateWait, TimeSpan.Zero, 0),
            verify: () => VerifySavedAsync(persistentPath, geometry));
    }

    /// <summary>
    /// Checks a saved index against its checksum the first time it is read. By then the package is being
    /// served and cannot be rebuilt in place, so a damaged index is removed and the next start scans again.
    /// </summary>
    private static async Task VerifySavedAsync(string persistentPath, SvodGeometry geometry)
    {
        try
        {
            await SvodHashIndex.VerifyChecksumAsync(persistentPath, geometry);
        }
        catch (InvalidDataException error)
        {
            SvodHashIndex.TryDelete(persistentPath);
            throw new InvalidDataException($"{error.Message} It was discarded; restart the server to rebuild it.", error);
        }
    }

    /// <summary>The header stores the title in a fixed 63-unit UTF-16 field; never split a surrogate pair.</summary>
    private static string TruncateTitle(string title)
    {
        if (title.Length <= MaxTitleCodeUnits)
            return title;
        int length = MaxTitleCodeUnits;
        if (char.IsHighSurrogate(title[length - 1]) && char.IsLowSurrogate(title[length]))
            length--;
        return title[..length];
    }

    private static async Task ValidateXdvdfsAsync(VirtualFile partition, CancellationToken cancellationToken)
    {
        var descriptor = new byte[SectorBytes];
        await partition.ReadExactlyAsync(XdvdfsDescriptorOffset, descriptor, cancellationToken);
        if (!descriptor.AsSpan(0, 20).SequenceEqual(XdvdfsMagic) ||
            !descriptor.AsSpan(0x7ec, 20).SequenceEqual(XdvdfsMagic))
            throw new InvalidDataException("Missing XDVDFS volume descriptor at partition offset 0x10000.");
        long rootStart = (long)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(20)) * SectorBytes;
        long rootLength = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(24));
        if (rootLength == 0 || rootStart > partition.Length || rootLength > partition.Length - rootStart)
            throw new InvalidDataException("XDVDFS root directory is outside the partition.");
    }

    private static GodPackage CreatePackage(VirtualFile isoPartition, GodMetadata info, SvodGeometry geometry,
        byte[] masterHash, string indexPath, bool persistent, IndexBuildInfo build, Func<Task>? verify = null)
    {
        byte[] header = GodHeader.Build(info, geometry, masterHash);
        string title = info.TitleId.ToString("X8");
        string contentTypeName = info.ContentType.ToString("X8");
        string package = info.PackageName;
        var root = ContentLayout.Create(title, contentTypeName, isoPartition.LastModified, out var contentType);
        var partsDir = new VirtualDirectory(package + ".data", isoPartition.LastModified);
        contentType.Add(new MemoryVirtualFile(package, header, isoPartition.LastModified));
        contentType.Add(partsDir);
        var index = new SvodIndexFile(indexPath, verify);
        for (int part = 0; part < geometry.PartCount; part++)
            partsDir.Add(new SvodPart($"Data{part:D4}", isoPartition, index,
                geometry.PartOffsets[part], part * Svod.PartBytes, geometry.PartLengths[part]));
        return new GodPackage(root, $"0000000000000000/{title}/{contentTypeName}/{package}", indexPath,
            GodHeader.ComputeContentIdentity(header), persistent, index, build);
    }
}
