using X360NetDrive.Server.God;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>An ISO to index: where it is on disk and how the library names it.</summary>
internal readonly record struct IsoSource(string Path, string Relative);

/// <summary>
/// What indexing one ISO produced: its item, warnings and open files, or the reason it was excluded.
/// ISOs are indexed concurrently, so a build records here and touches nothing shared; the indexer calls
/// <see cref="ApplyTo"/> in path order, which keeps items and warnings independent of timing.
/// The outcome owns the opened files until they are applied, and disposes them if they never are.
/// </summary>
internal sealed class IsoIndexOutcome(string relative) : IDisposable
{
    private readonly List<string> warnings = [];
    private string? exclusion;
    private Indexed? indexed;

    public string Relative { get; } = relative;

    public bool IsExcluded => exclusion is not null;

    /// <summary>How the hash index was obtained; null if the image was excluded before it got one.</summary>
    public IndexBuildInfo? Build { get; private set; }

    public void Warn(string reason) => warnings.Add(reason);

    public void Exclude(string reason) => exclusion = reason;

    public void Succeed(IsoItem item, SliceVirtualFile partition, EmbeddedProbe embedded, LibraryIdentity identity,
        LocalVirtualFile source, GodPackage package, IReadOnlyList<string> metadataFiles) =>
        (indexed, Build) = (new Indexed(item, partition, embedded, identity, source, package, metadataFiles), package.Build);

    /// <summary>Adds the outcome to the scan and hands it the opened files.</summary>
    public void ApplyTo(ScanContext ctx)
    {
        foreach (string reason in warnings)
            ctx.ReportWarning(Relative, reason);
        if (exclusion is not null)
        {
            ctx.Exclude("ISO", Relative, exclusion);
            return;
        }
        var result = indexed!;
        ctx.IsoItems.Add(result.Item);
        if (result.Embedded.Findings.Length > 0)
            ctx.EmbeddedProbes.Add((Relative, result.Partition, result.Embedded));
        ctx.Identities.Add(result.Identity);
        ctx.Touch(result.Source.LastModified);
        ctx.Resources.Add(result.Source);
        ctx.Resources.Add(result.Package);
        ctx.CacheFiles.Add(result.Package.IndexPath);
        ctx.CacheFiles.AddRange(result.MetadataFiles);
        indexed = null;
    }

    public void Dispose()
    {
        if (indexed is null)
            return;
        try { indexed.Package.Dispose(); }
        finally { indexed.Source.Dispose(); }
        indexed = null;
    }

    private sealed record Indexed(IsoItem Item, SliceVirtualFile Partition, EmbeddedProbe Embedded, LibraryIdentity Identity,
        LocalVirtualFile Source, GodPackage Package, IReadOnlyList<string> MetadataFiles);
}
