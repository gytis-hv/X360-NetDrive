using X360NetDrive.Server.Fat;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>
/// The scanned library: every ISO, GOD package and content package found, the catalog of games built from
/// them, and the single FAT32 volume that exposes all of them. Owns the opened sources.
/// </summary>
public sealed class GameLibrary : IDisposable
{
    private const string VolumeLabel = "X360NET";

    private readonly List<IDisposable> resources;

    /// <summary>The exported directory tree.</summary>
    public VirtualDirectory Root => Volume.Root;

    /// <summary>What the volume exposes: the tree and the sources it was built from.</summary>
    public LibraryVolumeInfo Volume { get; }

    /// <summary>The exported volume as a read-only disk image.</summary>
    public Fat32Disk Disk { get; }

    /// <summary>Identifies the sources and layout of this volume; it changes whenever the volume would.</summary>
    public string Snapshot { get; }

    /// <summary>Every source that was scanned successfully, whether or not the volume exposes it.</summary>
    public IReadOnlyList<LibraryGame> Games { get; }
    public IReadOnlyList<ImportedGod> GodPackages { get; }
    public IReadOnlyList<ImportedContent> ContentPackages { get; }

    /// <summary>Sources left out: unreadable or unsupported ones, and those whose package path was taken.</summary>
    public IReadOnlyList<ExcludedSource> Excluded { get; }
    public IReadOnlyList<LibraryWarning> Warnings { get; }

    /// <summary>Further copies of a package that is already exposed.</summary>
    public IReadOnlyList<LibraryDuplicate> Duplicates { get; }

    /// <summary>The exposed games.</summary>
    public IReadOnlyList<CatalogGame> Catalog { get; }
    public IReadOnlyList<GameGroup> GameGroups { get; }

    private GameLibrary(ScanResult scan, ScanProfile profile)
    {
        Games = scan.Items.OfType<IsoItem>().Select(item => item.Game).ToArray();
        GodPackages = scan.Items.OfType<GodItem>().Select(item => item.Package).ToArray();
        ContentPackages = scan.Items.OfType<ContentItem>().Select(item => item.Package).ToArray();
        Warnings = scan.Warnings;
        Snapshot = scan.Snapshot;
        resources = scan.Resources;

        var scanned = CatalogBuilder.Build(scan.Items);
        var canonical = GameGrouping.Deduplicate(scanned);
        var duplicateKeys = scanned.Select(Key).Except(canonical.Games.Select(Key)).ToHashSet();
        var (included, conflicts) = ExportPlan.Resolve(scan.Items, duplicateKeys);
        var includedKeys = included.Select(item => item.Key).ToHashSet();
        Catalog = canonical.Games.Where(game => includedKeys.Contains(Key(game))).ToArray();
        Duplicates = canonical.Duplicates;
        GameGroups = GameGrouping.Build(Catalog);
        Excluded = [.. scan.Excluded, .. conflicts];
        profile.Mark(ScanPhases.Catalog);

        var root = VolumeProjection.Project(scan.Root, included);
        Disk = new Fat32Disk(root, VolumeLabel, Convert.ToUInt32(Snapshot[..8], 16));
        Volume = new LibraryVolumeInfo(root,
            included.OfType<IsoItem>().Select(item => item.Game).ToArray(),
            included.OfType<GodItem>().Select(item => item.Package).ToArray(),
            included.OfType<ContentItem>().Select(item => item.Package).ToArray());
        profile.Mark(ScanPhases.Volume);

        static (string Kind, string Source) Key(CatalogGame game) => (game.Kind, game.Source);
    }

    public static Task<GameLibrary> OpenAsync(string? isoPath, string? isoRoot,
        string? titleName, string cacheDirectory, ILogger logger, string? godRoot = null,
        ScanProgress? progress = null, CancellationToken cancellationToken = default,
        int maxConcurrency = IsoImageIndexer.DefaultConcurrency, int? maxIsos = null, bool logTimings = false,
        ScanTuning? tuning = null, ScanProfile? profile = null) =>
        OpenAsync(scanner => scanner.ScanAsync(isoPath, isoRoot, titleName, godRoot), cacheDirectory, logger,
            progress, cancellationToken, maxConcurrency, maxIsos, logTimings, tuning, profile);

    /// <summary>
    /// Opens the library found under one or more folders, each both an ISO root and a GOD root. With several, what is
    /// found is named by its folder (see <see cref="RootLabels"/>), and images on different disks are hashed at the same time.
    /// </summary>
    public static Task<GameLibrary> OpenRootsAsync(IReadOnlyList<string> roots, string cacheDirectory, ILogger logger,
        ScanProgress? progress = null, CancellationToken cancellationToken = default,
        int maxConcurrency = IsoImageIndexer.DefaultConcurrency, int? maxIsos = null, bool logTimings = false,
        ScanTuning? tuning = null, ScanProfile? profile = null) =>
        OpenAsync(scanner => scanner.ScanRootsAsync(roots), cacheDirectory, logger,
            progress, cancellationToken, maxConcurrency, maxIsos, logTimings, tuning, profile);

    private static async Task<GameLibrary> OpenAsync(Func<LibraryScanner, Task<ScanResult>> scan,
        string cacheDirectory, ILogger logger, ScanProgress? progress, CancellationToken cancellationToken,
        int maxConcurrency, int? maxIsos, bool logTimings, ScanTuning? tuning, ScanProfile? profile)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrency);
        if (maxIsos is < 0)
            throw new ArgumentOutOfRangeException(nameof(maxIsos));
        if (tuning is { HashWorkers: < 1 or > ScanTuning.MaxHashWorkers })
            throw new ArgumentOutOfRangeException(nameof(tuning), "HashWorkers must be from 1 to 16.");
        if (tuning is { SkipIsos: < 0 })
            throw new ArgumentOutOfRangeException(nameof(tuning), "SkipIsos cannot be negative.");
        profile ??= new ScanProfile();
        var scanner = new LibraryScanner(logger, cacheDirectory, progress ?? new ScanProgress(), cancellationToken,
            maxConcurrency, maxIsos, logTimings, tuning, profile);
        try
        {
            var result = await scan(scanner);
            var library = new GameLibrary(result, profile);
            foreach (var conflict in library.Excluded.Skip(result.Excluded.Length))
                logger.LogWarning("Not exposed {Source}: {Reason}", conflict.Source, conflict.Reason);
            return library;
        }
        catch
        {
            DisposeResources(scanner.Resources);
            throw;
        }
    }

    private static void DisposeResources(List<IDisposable> resources)
    {
        for (int index = resources.Count - 1; index >= 0; index--)
            resources[index].Dispose();
        resources.Clear();
    }

    public void Dispose() => DisposeResources(resources);
}
