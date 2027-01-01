using System.Text.Json;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

internal sealed record ScanResult(LibraryItem[] Items, ExcludedSource[] Excluded, LibraryWarning[] Warnings,
    string Snapshot, List<IDisposable> Resources, VirtualDirectory Root);

internal sealed record LibraryIdentity(string SourcePath, long Length, long Modified, string VirtualPath,
    string? DisplayTitle = null);

/// <summary>
/// Everything a scan accumulates. The source readers (ISO, GOD root, embedded content) record what they
/// find here; the context owns the opened files until <see cref="ToResult"/> hands them over.
/// </summary>
internal sealed class ScanContext(ILogger logger, ScanProgress progress, CancellationToken cancellationToken,
    ScanTuning? tuning = null, ScanProfile? profile = null)
{
    private DateTimeOffset lastModified = DateTimeOffset.MinValue;

    public ILogger Logger { get; } = logger;
    public ScanProgress Progress { get; } = progress;
    public CancellationToken CancellationToken { get; } = cancellationToken;
    public ScanTuning Tuning { get; } = tuning ?? new ScanTuning();
    public ScanProfile Profile { get; } = profile ?? new ScanProfile();
    /// <summary>The gates that make hashing take turns on each disk.</summary>
    public HashGates HashGates { get; } = new((tuning ?? new ScanTuning()).HashWorkers, tuning?.DriveOf);
    public List<IsoItem> IsoItems { get; } = [];
    public List<GodItem> GodItems { get; } = [];
    public List<ContentItem> ContentItems { get; } = [];
    public List<ExcludedSource> Excluded { get; } = [];
    public List<LibraryWarning> Warnings { get; } = [];
    public List<LibraryIdentity> Identities { get; } = [];
    public List<LibraryIdentity> GodIdentities { get; } = [];
    /// <summary>What each indexed ISO holds that is exposed or reported besides the game: installer updates and downloadable content.</summary>
    public List<(string Source, SliceVirtualFile Partition, EmbeddedProbe Probe)> EmbeddedProbes { get; } = [];
    public ContentTree Content { get; } = new();
    public List<IDisposable> Resources { get; } = [];
    /// <summary>The cache files this library relies on; everything else in the cache directory is unused.</summary>
    public List<string> CacheFiles { get; } = [];

    public bool IsEmpty => IsoItems.Count == 0 && GodItems.Count == 0 && ContentItems.Count == 0;

    public void Touch(DateTimeOffset modified)
    {
        if (modified > lastModified)
            lastModified = modified;
    }

    public void ReportWarning(string relative, string reason)
    {
        Logger.LogWarning("ISO {Source}: {Reason}", relative, reason);
        Warnings.Add(new LibraryWarning(relative, reason));
    }

    public void Exclude(string what, string relative, string reason)
    {
        Logger.LogWarning("Excluded {What} {Source}: {Reason}", what, relative, reason);
        Excluded.Add(new ExcludedSource(relative, reason));
    }

    public ScanResult ToResult()
    {
        var root = new VirtualDirectory("", lastModified);
        if (Content.Root is not null)
            root.Add(Content.Root);
        LibraryItem[] items = [.. IsoItems, .. GodItems, .. ContentItems];
        return new ScanResult(items, Excluded.ToArray(), Warnings.ToArray(), ComputeSnapshot(root), Resources, root);
    }

    private string ComputeSnapshot(VirtualDirectory root)
    {
        string identity = JsonSerializer.Serialize(new
        {
            Layout = "auto-god-v6-4k",
            Sources = Identities,
            GodSources = GodIdentities,
            ContentPaths = ContentItems.Select(item => new { item.Package.Source, item.Package.PackagePath }),
            Directories = GetDirectoryIdentities(root)
        });
        return Hashing.ShortHex(identity, 24);
    }

    private static List<DirectoryIdentity> GetDirectoryIdentities(VirtualDirectory root)
    {
        var result = new List<DirectoryIdentity>();
        var pending = new Stack<(VirtualDirectory Directory, string Path)>();
        pending.Push((root, ""));
        while (pending.TryPop(out var entry))
        {
            result.Add(new DirectoryIdentity(entry.Path, entry.Directory.LastModified.UtcTicks));
            foreach (var child in entry.Directory.Children.OfType<VirtualDirectory>())
                pending.Push((child, entry.Path.Length == 0 ? child.Name : $"{entry.Path}/{child.Name}"));
        }
        return result.OrderBy(identity => identity.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(identity => identity.Path, StringComparer.Ordinal).ToList();
    }

    private sealed record DirectoryIdentity(string Path, long Modified);
}
