namespace X360NetDrive.Server.Library;

/// <summary>
/// Walks the configured ISO / GOD sources once and collects everything the library exposes.
/// Each kind of source has its own reader; this class decides which to run, in what order.
/// </summary>
internal sealed class LibraryScanner
{
    private readonly ScanContext ctx;
    private readonly IsoImageIndexer indexer;
    private readonly string cacheDirectory;
    private readonly int maxConcurrency;
    private readonly int? maxIsos;

    public LibraryScanner(ILogger logger, string cacheDirectory, ScanProgress progress,
        CancellationToken cancellationToken, int maxConcurrency = IsoImageIndexer.DefaultConcurrency,
        int? maxIsos = null, bool logTimings = false, ScanTuning? tuning = null, ScanProfile? profile = null)
    {
        ctx = new ScanContext(logger, progress, cancellationToken, tuning, profile);
        indexer = new IsoImageIndexer(ctx, cacheDirectory, maxConcurrency);
        this.cacheDirectory = cacheDirectory;
        this.maxConcurrency = maxConcurrency;
        this.maxIsos = maxIsos;
        if (logTimings)
            ctx.Profile.PhaseCompleted = phase => ctx.Logger.LogInformation(
                "Scan phase {Phase}: {ElapsedMs:F0} ms; {Opens} open(s), {Reads} read(s), {ReadMb:F1} MB",
                phase.Name, phase.Milliseconds, phase.Opens, phase.Reads, phase.BytesRead / 1048576.0);
    }

    /// <summary>The files opened so far; the caller disposes them if the scan or library construction fails.</summary>
    public List<IDisposable> Resources => ctx.Resources;

    public async Task<ScanResult> ScanAsync(string? isoPath, string? isoRoot, string? titleName, string? godRoot)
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
        ctx.Profile.Begin();
        string[] paths = EnumerateIsoPaths(source, single, recursive, importGod);
        var found = paths.Select(path => new IsoSource(path,
            recursive ? RelativePath(source, path) : Path.GetFileName(path))).ToArray();
        return await FinishAsync(found, titleName, recursive,
            importGod ? [(Path.GetFullPath(godRoot!), null)] : []);
    }

    /// <summary>
    /// Scans one or more library roots, each both an ISO root and a GOD root, as the server asks. With one
    /// root this is <see cref="ScanAsync"/> with the root as both; with several, what is found is named by its root's
    /// label (see <see cref="RootLabels"/>), roots in the order given and sorted within each.
    /// </summary>
    public async Task<ScanResult> ScanRootsAsync(IReadOnlyList<string> roots)
    {
        var prepared = RootLabels.Prepare(roots);
        ctx.Profile.Begin();
        var found = new List<IsoSource>();
        foreach (var (root, label) in prepared)
            foreach (string path in EnumerateIsoPaths(root, single: false, recursive: true, importGod: true))
                found.Add(new IsoSource(path, RootLabels.Name(label, RelativePath(root, path))));
        return await FinishAsync([.. found], titleName: null, recursive: true, prepared);
    }

    private async Task<ScanResult> FinishAsync(IsoSource[] discovered, string? titleName, bool recursive,
        IReadOnlyList<(string Path, string? Label)> godRoots)
    {
        var profile = ctx.Profile;
        var isoSources = Select(discovered);
        profile.Mark(ScanPhases.Discovery);

        await indexer.IndexAsync(isoSources, titleName, recursive);
        profile.Mark(ScanPhases.Indexing);
        if (!ctx.Tuning.SkipGodRoot)
            foreach (var (godRoot, label) in godRoots)
                await new GodRootImporter(ctx, cacheDirectory, maxConcurrency, label).ImportAsync(godRoot);
        profile.Mark(ScanPhases.GodRoot);
        new EmbeddedContentScanner(ctx).Expose();
        profile.Mark(ScanPhases.Embedded);

        if (ctx.IsEmpty)
            throw new InvalidDataException($"No supported ISO files or content packages could be exposed ({ctx.Excluded.Count} excluded). See the startup warnings.");
        // A scan that left images out has not seen every file the cache holds for the library.
        if (maxIsos is null && !ctx.Tuning.IsPartial)
            CacheJanitor.Sweep(cacheDirectory, ctx.CacheFiles, ctx.Logger);
        profile.Mark(ScanPhases.Sweep);
        var result = ctx.ToResult();
        profile.Mark(ScanPhases.Snapshot);
        return result;
    }

    /// <summary>Applies the filter, the skip and the limit, in that order, to the sorted ISOs.</summary>
    private IsoSource[] Select(IsoSource[] sources)
    {
        IEnumerable<IsoSource> selected = sources;
        var tuning = ctx.Tuning;
        if (tuning.IsoFilter is { } filter)
            selected = selected.Where(source => source.Relative.Contains(filter, StringComparison.OrdinalIgnoreCase));
        if (tuning.SkipIsos > 0)
            selected = selected.Skip(tuning.SkipIsos);
        if (maxIsos is int limit)
            selected = selected.Take(limit);
        var result = selected.ToArray();
        if (result.Length != sources.Length)
            ctx.Logger.LogInformation("Scanning {Selected} of {Found} ISO(s) found", result.Length, sources.Length);
        return result;
    }

    private static string[] EnumerateIsoPaths(string source, bool single, bool recursive, bool importGod)
    {
        if (!single && !recursive)
            return [];
        if (!(recursive || Directory.Exists(source)))
            return [source];
        if (!Directory.Exists(source))
            throw new DirectoryNotFoundException($"ISO root does not exist: {source}");
        var paths = Directory.EnumerateFiles(source, "*.iso", new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive
        }).Order(StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal).ToArray();
        if (paths.Length == 0 && !importGod)
            throw new InvalidDataException("No ISO files were found in the selected directory.");
        if (single && paths.Length != 1)
            throw new ArgumentException("The --iso directory must contain exactly one ISO; use --iso-root for a library.");
        return paths;
    }

    internal static string RelativePath(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
}
