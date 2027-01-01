using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using X360NetDrive.Server.Iso;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>
/// Remembers what was read from an ISO (its IDs, title, icon and content fingerprint), keyed by the file's
/// path, size and timestamp. Without it every restart walks each image's directory tree and decompresses
/// its executable to find the title. An entry is only a shortcut: one that is missing, damaged or stale is
/// ignored and the image is read again.
/// An image that carries installable content (a <c>Content</c> folder, a title update) also has what a scan made of
/// it saved: the packages to expose and the warnings to report, as an <see cref="EmbeddedProbe"/>. Using the entry
/// then costs no reads of the image at all. Such an entry is kept apart (see <see cref="TreePrefix"/>).
/// A library that is moved or renamed would miss every entry, and reading them again is what costs a cold start
/// minutes. So each entry is also reachable by a second key that does not involve the path: the image's file name,
/// the name of the folder it is in, its size and its timestamp (see <see cref="AliasPrefix"/>). An image found that
/// way is used only if its volume descriptor and root directory are what the entry saw, which takes two reads
/// instead of the twenty-odd that describing an image costs, and then gets an entry of its own.
/// </summary>
internal sealed class IsoMetadataCache(string directory)
{
    internal const string Prefix = "iso-v1-";

    /// <summary>
    /// Entries of images that carry content, which hold an <see cref="EmbeddedProbe"/>. They are not <see cref="Prefix"/>
    /// entries so that a version that knows nothing of them cannot take one for a complete description and expose
    /// the image without its content.
    /// </summary>
    internal const string TreePrefix = "iso-v2-";

    /// <summary>
    /// Small files that say which entry describes an image of a given file name, folder name, size and timestamp,
    /// wherever it lies. An alias only points: the entry it names is checked against the image before it is used, so
    /// a wrong or stale alias costs nothing but a read.
    /// </summary>
    internal const string AliasPrefix = "iso-alias-";

    private const int DescriptorOffset = 0x10000;
    private const int SectorBytes = 2048;
    private const int LargestRootBytes = 64 * 1024;

    /// <summary>Whether a cache file name is a saved entry or alias, or (with <paramref name="extension"/> ".tmp") an interrupted save.</summary>
    internal static bool IsEntry(string name, string extension) =>
        (name.StartsWith(Prefix, StringComparison.Ordinal) || name.StartsWith(TreePrefix, StringComparison.Ordinal) ||
            name.StartsWith(AliasPrefix, StringComparison.Ordinal)) &&
        name.EndsWith(extension, StringComparison.Ordinal);

    private sealed record Alias(string Entry);

    private sealed record Entry(long PartitionOffset, string Fingerprint, uint TitleId, uint MediaId,
        uint Version, uint BaseVersion, byte Platform, byte ExecutableType, byte DiscNumber, byte DiscCount,
        bool IsOriginalXbox, string? DisplayTitle, string? TitleWarning, byte[]? Icon,
        uint? OriginalRegion, uint? OriginalRating, uint[] DiscMediaIds, string? DiscSetWarning,
        EmbeddedProbe? Embedded = null, string? Check = null);

    public string PathFor(LocalVirtualFile file, bool withTree = false)
    {
        string key = JsonSerializer.Serialize(new { file.SourcePath, file.Length, Modified = file.LastModified.UtcTicks });
        return Path.Combine(directory,
            $"{(withTree ? TreePrefix : Prefix)}{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}.json");
    }

    /// <summary>The file that says which entry describes images like this one (see <see cref="AliasPrefix"/>).</summary>
    public string AliasFor(LocalVirtualFile file)
    {
        string key = JsonSerializer.Serialize(new
        {
            Name = Path.GetFileName(file.SourcePath),
            Folder = Path.GetFileName(Path.GetDirectoryName(file.SourcePath)),
            file.Length,
            Modified = file.LastModified.UtcTicks
        });
        return Path.Combine(directory,
            $"{AliasPrefix}{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}.json");
    }

    /// <summary>
    /// Returns the image as described by its saved entry, what a scan found in it, and the file that holds the
    /// entry, or null when there is no usable entry. The image's directory tree is not read: it is empty.
    /// An image that is found by its alias (it was moved) is given an entry at its new path.
    /// </summary>
    public async Task<(IsoImage Image, EmbeddedProbe Embedded, string Path)?> TryLoadAsync(LocalVirtualFile file,
        CancellationToken cancellationToken)
    {
        foreach (bool withTree in new[] { false, true })
        {
            string path = PathFor(file, withTree);
            if (await ReadEntryAsync(path, withTree, cancellationToken) is { } entry)
            {
                await WriteAliasAsync(file, path, onlyIfMissing: true, cancellationToken);
                return (Describe(file, entry), withTree ? entry.Embedded! : EmbeddedProbe.None, path);
            }
        }
        return await TryAdoptAsync(file, cancellationToken);
    }

    /// <summary>
    /// Finds the entry of an image that lies somewhere else than it did when it was described, makes sure it is
    /// that image, and saves it under the image's present path.
    /// </summary>
    private async Task<(IsoImage Image, EmbeddedProbe Embedded, string Path)?> TryAdoptAsync(LocalVirtualFile file,
        CancellationToken cancellationToken)
    {
        if (await ReadAliasAsync(file, cancellationToken) is not { } moved)
            return null;
        bool withTree = Path.GetFileName(moved).StartsWith(TreePrefix, StringComparison.Ordinal);
        if (await ReadEntryAsync(moved, withTree, cancellationToken) is not { Check: { } expected } entry ||
            await ComputeCheckAsync(file, entry.PartitionOffset, cancellationToken) != expected)
            return null;
        string adopted = PathFor(file, withTree);
        await StageAsync(adopted, await File.ReadAllBytesAsync(moved, cancellationToken), cancellationToken);
        await WriteAliasAsync(file, adopted, onlyIfMissing: false, cancellationToken);
        return (Describe(file, entry), withTree ? entry.Embedded! : EmbeddedProbe.None, adopted);
    }

    /// <summary>The entry an alias names, if it names one in this directory and not some other file.</summary>
    private async Task<string?> ReadAliasAsync(LocalVirtualFile file, CancellationToken cancellationToken)
    {
        try
        {
            string path = AliasFor(file);
            if (!File.Exists(path))
                return null;
            var alias = JsonSerializer.Deserialize<Alias>(await File.ReadAllBytesAsync(path, cancellationToken));
            if (alias?.Entry is not { Length: > 0 } entry || entry != Path.GetFileName(entry) ||
                entry.StartsWith(AliasPrefix, StringComparison.Ordinal) || !IsEntry(entry, ".json"))
                return null;
            return Path.Combine(directory, entry);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task WriteAliasAsync(LocalVirtualFile file, string entryPath, bool onlyIfMissing,
        CancellationToken cancellationToken)
    {
        string path = AliasFor(file);
        if (onlyIfMissing && File.Exists(path))
            return;
        await StageAsync(path, JsonSerializer.SerializeToUtf8Bytes(new Alias(Path.GetFileName(entryPath))), cancellationToken);
    }

    /// <summary>
    /// A digest of the image's XDVDFS volume descriptor (which carries the time the volume was made) and root directory
    /// (which lists the files and their sizes). Two images that agree in both, and in name, folder, size and timestamp,
    /// are the same image. Null if they cannot be read, which only costs the shortcut.
    /// </summary>
    private static async Task<string?> ComputeCheckAsync(LocalVirtualFile file, long partitionOffset,
        CancellationToken cancellationToken)
    {
        try
        {
            long descriptorAt = partitionOffset + DescriptorOffset;
            if (descriptorAt + SectorBytes > file.Length)
                return null;
            var descriptor = new byte[SectorBytes];
            await file.ReadExactlyAsync(descriptorAt, descriptor, cancellationToken);
            long root = partitionOffset + (long)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(20)) * SectorBytes;
            uint rootBytes = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(24));
            if (rootBytes is 0 or > LargestRootBytes || root + rootBytes > file.Length)
                return null;
            var table = new byte[rootBytes];
            await file.ReadExactlyAsync(root, table, cancellationToken);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(descriptor);
            hash.AppendData(table);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Writes a file through a staging file. Failing to save costs only the next restart's speed.</summary>
    private async Task StageAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        string staging = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(staging, bytes, cancellationToken);
            File.Move(staging, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Reads an entry, or returns null if it is missing, damaged, or lacks what an entry of its kind holds.</summary>
    private static async Task<Entry?> ReadEntryAsync(string path, bool withTree, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var entry = JsonSerializer.Deserialize<Entry>(await File.ReadAllBytesAsync(path, cancellationToken));
            if (entry is not { Fingerprint.Length: > 0, DiscMediaIds: not null } ||
                !IsoImage.PartitionOffsets.Contains(entry.PartitionOffset) ||
                (withTree && entry.Embedded is not { Findings: not null }))
                return null;
            return entry;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException or InvalidDataException)
        {
            return null;
        }
    }

    private static IsoImage Describe(LocalVirtualFile file, Entry entry) => new()
    {
        Partition = new SliceVirtualFile(IsoImage.PartitionName, file, entry.PartitionOffset,
            file.Length - entry.PartitionOffset),
        Root = new VirtualDirectory("", file.LastModified),
        PartitionOffset = entry.PartitionOffset, Fingerprint = entry.Fingerprint,
        TitleId = entry.TitleId, MediaId = entry.MediaId,
        Version = entry.Version, BaseVersion = entry.BaseVersion,
        Platform = entry.Platform, ExecutableType = entry.ExecutableType,
        DiscNumber = entry.DiscNumber, DiscCount = entry.DiscCount,
        IsOriginalXbox = entry.IsOriginalXbox,
        DisplayTitle = entry.DisplayTitle, TitleWarning = entry.TitleWarning, Icon = entry.Icon,
        OriginalRegion = entry.OriginalRegion, OriginalRating = entry.OriginalRating,
        DiscMediaIds = entry.DiscMediaIds, DiscSetWarning = entry.DiscSetWarning
    };

    /// <summary>
    /// Saves an entry through a staging file and returns where it belongs. Failing to save costs only the next
    /// restart's speed. An image that carries content is saved only if what was found in it can be trusted to
    /// stay true (<paramref name="saveable"/>, see <see cref="ProbeResult.Saveable"/>).
    /// </summary>
    public async Task<string> SaveAsync(LocalVirtualFile file, IsoImage iso, EmbeddedProbe embedded, bool saveable,
        CancellationToken cancellationToken)
    {
        bool withTree = EmbeddedProbeReader.HasCandidates(iso.Root);
        string path = PathFor(file, withTree);
        if (withTree && !saveable)
            return path;
        var entry = new Entry(iso.PartitionOffset, iso.Fingerprint, iso.TitleId, iso.MediaId, iso.Version,
            iso.BaseVersion, iso.Platform, iso.ExecutableType, iso.DiscNumber, iso.DiscCount, iso.IsOriginalXbox,
            iso.DisplayTitle, iso.TitleWarning, iso.Icon, iso.OriginalRegion, iso.OriginalRating,
            iso.DiscMediaIds, iso.DiscSetWarning, withTree ? embedded : null,
            await ComputeCheckAsync(file, iso.PartitionOffset, cancellationToken));
        await StageAsync(path, JsonSerializer.SerializeToUtf8Bytes(entry), cancellationToken);
        await WriteAliasAsync(file, path, onlyIfMissing: false, cancellationToken);
        return path;
    }
}
