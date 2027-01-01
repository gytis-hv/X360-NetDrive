using X360NetDrive.Server.God;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Tests;

internal static class GodPackageFixtures
{
    /// <summary>Builds a package from flat arguments, so a test names only what it varies.</summary>
    internal static Task<GodPackage> CreateGodAsync(VirtualFile isoPartition, string title, uint titleId,
        uint mediaId, string cacheDirectory, uint version = 0, uint baseVersion = 0,
        byte discNumber = 1, byte discCount = 1, byte platform = 0, byte executableType = 0,
        bool originalXbox = false, string? cacheKey = null,
        VirtualFile? scanPartition = null, SemaphoreSlim? buildGate = null,
        CancellationToken cancellationToken = default) =>
        GodPackage.CreateAsync(isoPartition,
            new GodMetadata(title, titleId, mediaId)
            {
                Version = version, BaseVersion = baseVersion, DiscNumber = discNumber, DiscCount = discCount,
                Platform = platform, ExecutableType = executableType, OriginalXbox = originalXbox
            },
            new SvodIndexOptions(cacheDirectory)
            {
                CacheKey = cacheKey,
                ScanPartition = scanPartition, BuildGate = buildGate
            },
            cancellationToken);
}
