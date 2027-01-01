using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Iso;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>
/// Opens ISO images, derives their display titles and builds the GOD view that is exported for each.
/// ISOs are indexed concurrently: opening one is a handful of small reads, and on a spinning disk or a
/// network share their latency dominates, so overlapping them hides it. Hashing a new image is different:
/// it is bound by disk bandwidth and by the CPU, which a single scan already saturates, so those scans
/// take turns instead of competing (and making a spinning disk seek between them).
/// What an image yields is remembered: its metadata by path, so a restart does not read it again, and its
/// hash index by content, so moving or renaming the library does not hash it again.
/// </summary>
internal sealed class IsoImageIndexer(ScanContext ctx, string cacheDirectory, int maxConcurrency = IsoImageIndexer.DefaultConcurrency)
{
    internal const int DefaultConcurrency = 8;

    private readonly IsoMetadataCache metadataCache = new(cacheDirectory);
    private int finished;

    /// <summary>
    /// Indexes every source and adds the results to the scan in the order given. If any build fails the
    /// rest are cancelled and drained, their files are released, and the first failure (in order) is thrown.
    /// </summary>
    public async Task IndexAsync(IReadOnlyList<IsoSource> sources, string? titleName, bool recursive)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        var outcomes = await BuildAllAsync(sources, titleName, recursive);
        try
        {
            foreach (var outcome in outcomes)
                outcome.ApplyTo(ctx);
        }
        finally
        {
            foreach (var outcome in outcomes)
                outcome.Dispose();
        }
    }

    private async Task<List<IsoIndexOutcome>> BuildAllAsync(IReadOnlyList<IsoSource> sources,
        string? titleName, bool recursive)
    {
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken);
        using var slots = new SemaphoreSlim(maxConcurrency);
        ctx.Progress.Begin(sources.Count, sources.Sum(source => SizeOf(source.Path)));
        var builds = new List<Task<IsoIndexOutcome>>(sources.Count);
        try
        {
            for (int ordinal = 0; ordinal < sources.Count; ordinal++)
            {
                var source = sources[ordinal];
                int place = ordinal;
                await slots.WaitAsync(abort.Token);
                builds.Add(Task.Run(async () =>
                {
                    try { return await BuildAsync(source, place, titleName, recursive, abort.Token); }
                    catch { abort.Cancel(); throw; }
                    finally { slots.Release(); }
                }));
            }
        }
        catch (OperationCanceledException)
        {
            // A build failed or the caller cancelled. The builds already started are drained below.
        }

        // Wait for every started build: WhenAny hands back the finished WhenAll without throwing, so no build
        // is still using its files when the results are inspected or cleaned up.
        await Task.WhenAny(Task.WhenAll(builds));

        var outcomes = new List<IsoIndexOutcome>(builds.Count);
        Exception? failure = null;
        foreach (var build in builds)
        {
            if (build.IsCompletedSuccessfully)
                outcomes.Add(build.Result);
            else if (build.Exception?.InnerException is Exception error)
                failure ??= error;
        }
        if (outcomes.Count == sources.Count)
            return outcomes;

        foreach (var outcome in outcomes)
            outcome.Dispose();
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
        throw new OperationCanceledException(ctx.CancellationToken);
    }

    /// <summary>The size of a source, or zero if it cannot be told (it is then reported when it is opened).</summary>
    private static long SizeOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }

    private async Task<IsoIndexOutcome> BuildAsync(IsoSource source, int ordinal, string? titleName, bool recursive,
        CancellationToken cancellationToken)
    {
        var outcome = new IsoIndexOutcome(source.Relative);
        LocalVirtualFile? file = null;
        GodPackage? god = null;
        using var activity = ctx.Progress.Enter(source.Relative, SizeOf(source.Path), ordinal);
        var total = Stopwatch.StartNew();
        long sourceBytes = 0;
        bool metadataCached = false;
        double metadataMs = 0;
        try
        {
            ctx.Logger.LogInformation("Indexing ISO {Source}", source.Relative);
            file = new LocalVirtualFile(source.Path);
            sourceBytes = file.Length;
            IsoImage iso;
            EmbeddedProbe embedded;
            string metadataPath;
            if (await metadataCache.TryLoadAsync(file, cancellationToken) is var (saved, savedEmbedded, savedPath))
                (iso, embedded, metadataPath, metadataCached) = (saved, savedEmbedded, savedPath, true);
            else
            {
                iso = await IsoImage.OpenAsync(file, readTitle: true, cancellationToken);
                // Looked at once, here, while up to maxConcurrency images are indexed together, and then saved with the
                // rest of what the image says, so a restart does not read its directories or packages again.
                var (probe, saveable) = EmbeddedProbeReader.HasCandidates(iso.Root)
                    ? await EmbeddedProbeReader.ReadAsync(iso.Root, cancellationToken)
                    : new ProbeResult(EmbeddedProbe.None, true);
                embedded = probe;
                metadataPath = await metadataCache.SaveAsync(file, iso, embedded, saveable, cancellationToken);
            }
            metadataMs = total.Elapsed.TotalMilliseconds;
            if (iso.DiscSetWarning is not null)
                outcome.Warn(iso.DiscSetWarning);
            string title = ChooseTitle(iso, outcome, source, titleName);
            CheckExportable(iso, outcome, title);
            god = await CreateGodAsync(file, source.Path, iso, title, activity, cancellationToken);
            string packagePath = $"Content/{god.PackageRelativePath}";
            var game = ToGame(source.Relative, title, iso, file.Length, packagePath, god.ContentIdentity);
            outcome.Succeed(new IsoItem(game, ContentTree.WrapRoot(god.ContentRoot)), iso.Partition, embedded,
                new LibraryIdentity(file.SourcePath, file.Length, file.LastModified.UtcTicks, packagePath, title),
                file, god, [metadataPath, metadataCache.AliasFor(file)]);
            file = null;
            god = null;
        }
        catch (Exception error) when (recursive && ContentTree.IsSkippable(error))
        {
            outcome.Exclude(error.Message);
        }
        finally
        {
            try { god?.Dispose(); }
            finally { file?.Dispose(); }
        }
        Record(source, sourceBytes, outcome.IsExcluded, metadataCached, metadataMs, total.Elapsed.TotalMilliseconds,
            outcome.Build);
        return outcome;
    }

    /// <summary>Adds what indexing the ISO cost to the profile, and logs it when the scan is asked to.</summary>
    private void Record(IsoSource source, long sourceBytes, bool excluded, bool metadataCached, double metadataMs,
        double totalMs, IndexBuildInfo? build)
    {
        string index = build is { } info ? info.Origin.ToString().ToLowerInvariant() : "none";
        double gateMs = build?.GateWait.TotalMilliseconds ?? 0;
        double hashMs = build?.Scan.TotalMilliseconds ?? 0;
        double indexMs = excluded ? 0 : Math.Max(0, totalMs - metadataMs);
        ctx.Profile.Add(new IsoTiming(source.Relative, sourceBytes, excluded, metadataCached, index, metadataMs,
            indexMs, gateMs, hashMs, totalMs, build?.BytesScanned ?? 0));
        if (ctx.Profile.LogEachIso)
            ctx.Logger.LogInformation(
                "Indexed ISO {Source} ({Finished}/{Total}): metadata {Metadata} {MetadataMs:F0} ms; hash index {Index} {IndexMs:F0} ms " +
                "(waited {GateMs:F0} ms, scanned {ScanMs:F0} ms); {SourceMb:F0} MB",
                source.Relative, Interlocked.Increment(ref finished), ctx.Progress.Total,
                metadataCached ? "cached" : "read", metadataMs, index, indexMs, gateMs, hashMs, sourceBytes / 1048576.0);
    }

    /// <summary>Rejects an ISO that cannot be exported and warns about metadata that will be carried over as-is.</summary>
    private static void CheckExportable(IsoImage iso, IsoIndexOutcome outcome, string title)
    {
        if (iso.TitleId == 0)
            throw new InvalidDataException("Automatic GOD export requires a nonzero title ID; ISO execution metadata is missing or invalid.");
        if (!iso.IsOriginalXbox && iso.DiscNumber == 0 && iso.DiscCount == 0)
            outcome.Warn("Disc number and count are unspecified (0/0); preserving the original metadata in the GOD header.");
        if (title.Length > GodPackage.MaxTitleCodeUnits)
            outcome.Warn("GOD header display title truncated to fit its UTF-16 field; the catalog retains the full title.");
    }

    /// <summary>
    /// Builds the GOD view of an ISO. The hash index is scanned through a separate sequential handle and is
    /// cached by the image's content fingerprint, size and timestamp, so an unchanged ISO is not rescanned
    /// even after it is moved; scans of new images take turns.
    /// </summary>
    private async Task<GodPackage> CreateGodAsync(LocalVirtualFile file, string path, IsoImage iso, string title,
        IIndexBuildObserver observer, CancellationToken cancellationToken)
    {
        long modified = file.LastModified.UtcTicks;
        var metadata = new GodMetadata(title, iso.TitleId, iso.MediaId)
        {
            Version = iso.Version,
            BaseVersion = iso.BaseVersion,
            DiscNumber = iso.IsOriginalXbox ? (byte)1 : iso.DiscNumber,
            DiscCount = iso.IsOriginalXbox ? (byte)1 : iso.DiscCount,
            Platform = iso.Platform,
            ExecutableType = iso.ExecutableType,
            OriginalXbox = iso.IsOriginalXbox
        };
        var index = new SvodIndexOptions(cacheDirectory)
        {
            CacheKey = JsonSerializer.Serialize(new
            {
                iso.Fingerprint,
                file.Length,
                Modified = modified,
                iso.PartitionOffset,
                PartitionBytes = iso.Partition.Length
            }),
            OpenScanPartition = () =>
            {
                var scanFile = SequentialScanFile.Open(path, ctx.Tuning.CachedReads);
                try
                {
                    return (new SliceVirtualFile(iso.Partition.Name, scanFile, iso.PartitionOffset, iso.Partition.Length), scanFile);
                }
                catch
                {
                    scanFile.Dispose();
                    throw;
                }
            },
            BuildGate = ctx.HashGates.For(path),
            PlaceholderKey = ctx.Tuning.SkipHashing ? $"{iso.Fingerprint}:{iso.Partition.Length}" : null,
            Observer = observer
        };
        return await GodPackage.CreateAsync(iso.Partition, metadata, index, cancellationToken);
    }

    private static LibraryGame ToGame(string relative, string title, IsoImage iso, long sourceBytes,
        string packagePath, string contentIdentity) =>
        new(relative, title, $"{iso.TitleId:X8}", $"{iso.MediaId:X8}",
            iso.DiscNumber, iso.DiscCount, packagePath)
        {
            Icon = iso.Icon,
            IsOriginalXbox = iso.IsOriginalXbox,
            SourceBytes = sourceBytes,
            OriginalRegion = iso.OriginalRegion,
            OriginalRating = iso.OriginalRating,
            Version = iso.Version,
            DiscMediaIds = iso.DiscMediaIds,
            ContentIdentity = contentIdentity
        };

    private static string ChooseTitle(IsoImage iso, IsoIndexOutcome outcome, IsoSource source, string? titleName)
    {
        string title = titleName ?? iso.DisplayTitle ?? Path.GetFileNameWithoutExtension(source.Path);
        if (titleName is null && (iso.TitleId == 0xffed2000 || InstallerTitle.IsExplicit(source.Relative)))
        {
            title = InstallerTitle.Make(source.Relative, out bool truncated);
            if (truncated)
                outcome.Warn("Installer display title truncated to fit its GOD header.");
        }
        if (titleName is null && iso.DisplayTitle is null)
            outcome.Warn($"Using ISO filename for display title: {iso.TitleWarning}");
        return title;
    }
}
