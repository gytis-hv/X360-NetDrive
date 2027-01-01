using X360NetDrive.Server.Library;

namespace X360NetDrive.Server.Http;

// JSON answers of /health and /manifest. Property order is the wire order.

/// <summary>
/// <c>status</c> is <c>indexing</c> (HTTP 503) until the library is open, then <c>ready</c>. While indexing,
/// <c>bytesIndexed</c> of <c>bytesTotal</c> counts the images done, <c>hashMegabytesPerSecond</c> is how fast
/// new images are being read, and <c>etaSeconds</c> estimates what is left (both are null until known).
/// </summary>
public sealed record HealthResponse(string Status, int Games, int GodPackages, int ContentPackages,
    int Excluded, int Warnings, int IsosIndexed, int IsosTotal, long BytesIndexed = 0, long BytesTotal = 0,
    double? HashMegabytesPerSecond = null, double? EtaSeconds = null);

/// <summary>The one disk this server gives its Pis, and what the disk exposes.</summary>
public sealed record ManifestResponse(string Snapshot, long DiskBytes, int SectorBytes,
    IReadOnlyList<LibraryGame> Games, IReadOnlyList<ImportedGod> GodPackages,
    IReadOnlyList<ImportedContent> ContentPackages,
    IReadOnlyList<ExcludedSource> Excluded, IReadOnlyList<LibraryWarning> Warnings,
    IReadOnlyList<LibraryDuplicate> Duplicates);
