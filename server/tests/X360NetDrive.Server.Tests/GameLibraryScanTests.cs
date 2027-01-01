using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Fat;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Http;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

public sealed class GameLibraryScanTests
{
    [Fact]
    public void CatalogBuilder_GroupsAddonsByTitleWithoutChangingTheirOrder()
    {
        var export = new VirtualDirectory("", DateTimeOffset.UnixEpoch);
        var game = new LibraryGame("game.iso", "Game", "abcd1234", "00000001", 1, 1, "unused");
        var unknown = game with { Source = "unknown.iso", TitleId = "00000000" };
        LibraryItem[] items =
        [
            new IsoItem(game, export),
            new IsoItem(unknown, export),
            new ContentItem(new ImportedContent("first", "Content/0000000000000000/ABCD1234/00000002/first")),
            new ContentItem(new ImportedContent("other", "Content/0000000000000000/12345678/00000002/other")),
            new ContentItem(new ImportedContent("arcade", "Content/0000000000000000/ABCD1234/000D0000/arcade")),
            new ContentItem(new ImportedContent("second", "Content/0000000000000000/abcd1234/000B0000/second")),
            new ContentItem(new ImportedContent("unknown", "Content/0000000000000000/00000000/00000002/unknown"))
        ];

        var catalog = CatalogBuilder.Build(items);

        Assert.Equal(new[] { "first", "second" }, catalog[0].AvailableContent.Select(content => content.Source));
        Assert.Empty(catalog[1].AvailableContent);
        Assert.Equal("arcade", catalog[2].Source);
    }

    [Fact]
    public async Task OpenAsync_LimitedIsoScanStillImportsUnselectedContentIsoOnCacheHit()
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        WriteIso(root, "a.iso", 1, 2, 1, 1, 0x31);
        WriteContentPackage(root, "z", "content.iso", 1, 2);
        string cache = Path.Combine(temp.Path, "cache");

        using var first = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance,
            godRoot: root, maxIsos: 1);
        using var second = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance,
            godRoot: root, maxIsos: 1);

        Assert.Equal("z/content.iso", Assert.Single(second.ContentPackages).Source);
        Assert.Equal(first.ContentPackages, second.ContentPackages);
        Assert.Equal(first.Excluded, second.Excluded);
        Assert.Equal(first.Snapshot, second.Snapshot);
    }

    [Fact]
    public async Task OpenAsync_ConcurrentContentProbesPreserveOrderAndResults()
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        WriteContentPackage(root, "a", "same", 0x12345678, 2);
        WriteContentPackage(root, "b", "SAME", 0x12345678, 2);
        WriteContentPackage(root, "c", "content.iso", 0x12345679, 2);
        var broken = WriteContentPackage(root, "d", "truncated", 0x12345680, 2);
        await File.WriteAllBytesAsync(broken, "LIVE"u8.ToArray());
        WriteExistingGod(root, "e", "package", 0x12345681, 0x7000);
        string cache = Path.Combine(temp.Path, "cache");

        using var sequential = await GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance,
            godRoot: root, maxConcurrency: 1);
        using var parallel = await GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance,
            godRoot: root, maxConcurrency: 4);

        Assert.Equal(new[] { "a/same", "c/content.iso" }, parallel.ContentPackages.Select(item => item.Source));
        Assert.Single(parallel.GodPackages);
        Assert.Equal(2, parallel.Excluded.Count);
        Assert.Equal(sequential.ContentPackages, parallel.ContentPackages);
        Assert.Equal(sequential.GodPackages, parallel.GodPackages);
        Assert.Equal(sequential.Excluded, parallel.Excluded);
        Assert.Equal(sequential.Snapshot, parallel.Snapshot);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task OpenAsync_LimitedIsoScanKeepsContentAndDoesNotSweepOtherIndexes(int maxIsos)
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        WriteIso(root, "a.iso", 1, 2, 1, 1, 0x31);
        WriteIso(root, "b.iso", 3, 4, 1, 1, 0x32);
        WriteContentPackage(root, "content", "addon", 1, 2);
        string cache = Path.Combine(temp.Path, "cache");
        Directory.CreateDirectory(cache);
        string oldIndex = Path.Combine(cache, "svod-v1-" + new string('A', 64) + ".hashes");
        await File.WriteAllBytesAsync(oldIndex, [1]);
        File.SetLastWriteTimeUtc(oldIndex, DateTime.UtcNow.AddDays(-40));

        using var library = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance,
            godRoot: root, maxIsos: maxIsos);

        Assert.Equal(maxIsos, library.Games.Count);
        if (maxIsos == 1)
            Assert.Equal("a.iso", Assert.Single(library.Games).Source);
        Assert.Single(library.ContentPackages);
        Assert.True(File.Exists(oldIndex));
    }

    [Fact]
    public async Task OpenAsync_DoesNotProbeAnIndexedIsoAsLooseContent()
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        string iso = WriteIso(root, "game.iso", 1, 2, 1, 1, 0x31);
        // The first sectors of an image are unused, so this signature changes nothing about the ISO; it would
        // make the file look like a (broken) content package to anything that opened it as one.
        byte[] image = await File.ReadAllBytesAsync(iso);
        "LIVE"u8.CopyTo(image);
        await File.WriteAllBytesAsync(iso, image);
        File.SetLastWriteTimeUtc(iso, FixedTime);
        Directory.CreateDirectory(Path.Combine(root, "addons"));
        await File.WriteAllBytesAsync(Path.Combine(root, "addons", "stray.iso"), "LIVE"u8.ToArray());

        using var library = await GameLibrary.OpenAsync(null, root, null, Path.Combine(temp.Path, "cache"),
            NullLogger.Instance, godRoot: root);

        Assert.Equal("game.iso", Assert.Single(library.Games).Source);
        // A file that could not be indexed as an ISO is still looked at as content, as it always was: it is
        // left out once for each. The image that was indexed is not looked at again, so it is never left out.
        Assert.All(library.Excluded, item => Assert.Equal("addons/stray.iso", item.Source));
        Assert.Contains(library.Excluded, item => item.Reason.Contains("XDVDFS", StringComparison.Ordinal));
        Assert.Contains(library.Excluded, item => item.Reason.Contains("Could not inspect GOD source", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAsync_CombinesOriginalAnd360IsosGodArcadeAndAddons()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteIso(root, "360.iso", 1, 2, 1, 1, 0x31, displayTitle: "Xbox 360 Game");
        WriteIso(root, "original.iso", 0, 0, 0, 0, 0x32,
            executableOverride: CreateOriginalExecutable(0x56550022, "Original"), executableName: "default.xbe");
        WriteExistingGod(root, "god", "godfile", 0x44500802, 0x7000);
        var arcade = WriteContentPackage(root, "arcade", "arcadefile", 0x58410957, 0x000d0000);
        WriteContentPackage(root, "addon", "addonfile", 0x58410957, 2);

        using var library = await GameLibrary.OpenAsync(null, root, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);

        Assert.Empty(library.Excluded);
        Assert.Equal(library.Games, library.Volume.Games);
        Assert.Equal(library.GodPackages, library.Volume.GodPackages);
        Assert.Equal(library.ContentPackages, library.Volume.ContentPackages);
        Assert.Equal(2, library.Volume.Games.Length);
        Assert.Contains(library.Volume.Games, game =>
            game.PackagePath == "Content/0000000000000000/00000001/00007000/00000002");
        Assert.Contains(library.Volume.Games, game =>
            game.PackagePath == "Content/0000000000000000/56550022/00005000/56550022");
        var imported = Assert.Single(library.Volume.GodPackages);
        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(imported.PackagePath));
        Assert.Equal(2, library.Volume.ContentPackages.Length);
        var file = Assert.IsAssignableFrom<VirtualFile>(
            library.Root.Find("Content/0000000000000000/58410957/000D0000/arcadefile"));
        var actual = new byte[file.Length];
        await file.ReadExactlyAsync(0, actual);
        Assert.Equal(await File.ReadAllBytesAsync(arcade), actual);
        Assert.NotNull(library.Root.Find("Content/0000000000000000/58410957/00000002/addonfile"));
    }

    [Fact]
    public async Task OpenAsync_RejectsMalformedAndDuplicateContentPackages()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteContentPackage(root, "a", "arcade", 0x58410957, 0x000d0000);
        WriteContentPackage(root, "b", "ARCADE", 0x58410957, 0x000d0000);
        var invalid = WriteContentPackage(root, "c", "broken", 0x58410957, 0x000d0000);
        var data = await File.ReadAllBytesAsync(invalid);
        data[0x379] = 0;
        await File.WriteAllBytesAsync(invalid, data);

        using var library = await GameLibrary.OpenAsync(null, null, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);
        Assert.Single(library.ContentPackages);
        Assert.Contains(library.Excluded, item => item.Reason.Contains("Duplicate content", StringComparison.Ordinal));
        Assert.Contains(library.Excluded, item => item.Reason.Contains("STFS metadata", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAsync_ContentPackageChangesAffectSnapshot()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        var path = WriteContentPackage(root, "arcade", "package", 0x58410957, 0x000d0000);
        string before;
        using (var library = await GameLibrary.OpenAsync(null, null, null,
                   Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root))
            before = library.Snapshot;
        File.SetLastWriteTimeUtc(path, FixedTime.AddMinutes(1));
        using var changed = await GameLibrary.OpenAsync(null, null, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);
        Assert.NotEqual(before, changed.Snapshot);
    }

    [Fact]
    public async Task OpenAsync_ImportsNestedGodPackagesIntoNativeContentAndPreservesBytes()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "packages");
        var files = WriteExistingGod(root, "downloads/nested", "F80225C335658B915BCE", 0x44500802, 0x7000);
        using var library = await GameLibrary.OpenAsync(null, null, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);

        Assert.Empty(library.Games);
        Assert.Empty(library.Excluded);
        var package = Assert.Single(library.GodPackages);
        Assert.Equal("Content/0000000000000000/44500802/00007000/F80225C335658B915BCE", package.PackagePath);
        var header = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(package.PackagePath));
        var part = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(package.PackagePath + ".data/Data0000"));
        var headerBytes = new byte[header.Length];
        var partBytes = new byte[part.Length];
        await header.ReadExactlyAsync(0, headerBytes);
        await part.ReadExactlyAsync(0, partBytes);
        Assert.Equal(await File.ReadAllBytesAsync(files.Header), headerBytes);
        Assert.Equal(await File.ReadAllBytesAsync(files.Part), partBytes);
    }

    [Fact]
    public async Task OpenAsync_CombinesIsoAndGodAndSeparatesIncompleteFromDuplicatePackages()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        WriteIso(isoRoot, "game.iso", 1, 2, 1, 1, 0x51);
        var godRoot = Path.Combine(temp.Path, "god");
        WriteExistingGod(godRoot, "a", "PACKAGE", 0x12345678, 0x7000);
        WriteExistingGod(godRoot, "b", "package", 0x12345678, 0x7000);
        var incomplete = WriteExistingGod(godRoot, "c", "broken", 0xabcdef01, 0x5000);
        File.Delete(incomplete.Part);
        using var library = await GameLibrary.OpenAsync(null, isoRoot, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: godRoot);

        var generated = Assert.Single(library.Volume.Games);
        Assert.Equal("Content/0000000000000000/00000001/00007000/00000002", generated.PackagePath);
        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(generated.PackagePath));
        Assert.Equal(2, library.GodPackages.Count);
        var imported = Assert.Single(library.Volume.GodPackages);
        Assert.Equal("a/PACKAGE.data", imported.Source);
        Assert.Equal("Content/0000000000000000/12345678/00007000/PACKAGE", imported.PackagePath);
        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(imported.PackagePath));
        var duplicate = Assert.Single(library.Duplicates);
        Assert.Equal("b/package.data", duplicate.Source);
        Assert.Equal(imported.Source, duplicate.CanonicalSource);
        var excluded = Assert.Single(library.Excluded);
        Assert.Equal("c/broken.data", excluded.Source);
        Assert.Contains("header requires", excluded.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsync_GodSnapshotChangesWhenPartChanges()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "god");
        var files = WriteExistingGod(root, "game", "package", 0x12345678, 0x5000);
        string before;
        using (var library = await GameLibrary.OpenAsync(null, null, null,
                   Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root))
            before = library.Snapshot;
        File.SetLastWriteTimeUtc(files.Part, FixedTime.AddMinutes(1));
        using var changed = await GameLibrary.OpenAsync(null, null, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);
        Assert.NotEqual(before, changed.Snapshot);
        Assert.Contains("/00005000/", Assert.Single(changed.GodPackages).PackagePath, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0x340)]
    [InlineData(0x379)]
    [InlineData(0x3a0)]
    [InlineData(0x3a8)]
    [InlineData(0x3ac)]
    public async Task OpenAsync_RejectsInvalidGodDescriptorAndReleasesFiles(int offset)
    {
        using var temp = new TemporaryDirectory();
        var files = WriteExistingGod(temp.Path, "game", "package", 0x12345678, 0x7000);
        var header = await File.ReadAllBytesAsync(files.Header);
        header[offset] ^= 1;
        await File.WriteAllBytesAsync(files.Header, header);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ExistingGodPackage.OpenAsync(files.Header + ".data", CancellationToken.None));
        using var exclusiveHeader = File.Open(files.Header, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var exclusivePart = File.Open(files.Part, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task OpenAsync_ReportsOrphanGodHeader()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "god");
        WriteExistingGod(root, "good", "package", 0x12345678, 0x7000);
        var orphan = WriteExistingGod(root, "bad", "orphan", 0x12345679, 0x7000);
        File.Delete(orphan.Part);
        Directory.Delete(orphan.Header + ".data");
        using var library = await GameLibrary.OpenAsync(null, null, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);

        Assert.Single(library.GodPackages);
        Assert.Contains(library.Excluded, item => item.Source == "bad/orphan" &&
            item.Reason.Contains("no matching .data", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAsync_RejectsMissingHeaderAndNonconsecutiveParts()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "god");
        WriteExistingGod(root, "good", "package", 1, 0x7000);
        var missing = WriteExistingGod(root, "missing", "package", 2, 0x7000);
        File.Delete(missing.Header);
        var gap = WriteExistingGod(root, "gap", "package", 3, 0x7000);
        File.Move(gap.Part, Path.Combine(Path.GetDirectoryName(gap.Part)!, "Data0001"));
        using var library = await GameLibrary.OpenAsync(null, null, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);

        Assert.Single(library.GodPackages);
        Assert.Contains(library.Excluded, item => item.Reason.Contains("matching header", StringComparison.Ordinal));
        Assert.Contains(library.Excluded, item => item.Reason.Contains("consecutive", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAsync_ImportedGodWinsThePackagePathOverAGeneratedGod()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        WriteIso(isoRoot, "game.iso", 1, 2, 1, 1, 0x51);
        var godRoot = Path.Combine(temp.Path, "god");
        WriteExistingGod(godRoot, "game", "00000002", 1, 0x7000);
        using var library = await GameLibrary.OpenAsync(null, isoRoot, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: godRoot);

        const string packagePath = "Content/0000000000000000/00000001/00007000/00000002";
        Assert.Equal(packagePath, Assert.Single(library.Games).PackagePath);
        Assert.Equal(packagePath, Assert.Single(library.GodPackages).PackagePath);
        Assert.Empty(library.Duplicates);
        var imported = Assert.Single(library.Catalog);
        Assert.Equal("god", imported.Kind);
        var excluded = Assert.Single(library.Excluded);
        Assert.Equal("game.iso", excluded.Source);
        Assert.Contains(packagePath, excluded.Reason);
        Assert.Contains(imported.Source, excluded.Reason);
        Assert.Empty(library.Volume.Games);
        Assert.Equal(imported.Source, Assert.Single(library.Volume.GodPackages).Source);
        var data = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(packagePath + ".data/Data0000"));
        var bytes = new byte[4];
        await data.ReadExactlyAsync(0, bytes);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, bytes);
    }

    [Fact]
    public async Task OpenAsync_ExportsXbox360PackageWithoutGamesTree()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        WriteIso(isoRoot, "game.iso", 0x12345678, 0x55667788, 1, 1, 0x51);

        using var library = await GameLibrary.OpenAsync(null, isoRoot, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var packagePath = "Content/0000000000000000/12345678/00007000/55667788";
        var header = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(packagePath));
        var data = Assert.IsAssignableFrom<VirtualFile>(
            library.Root.Find(packagePath + ".data/Data0000"));
        var headerBytes = new byte[0xB000];
        await header.ReadExactlyAsync(0, headerBytes);
        var game = Assert.Single(library.Games);

        Assert.Equal(packagePath, game.PackagePath);
        Assert.Null(library.Root.Find("Games"));
        Assert.NotNull(library.Root.Find("Content"));
        Assert.Equal(0x7000u, BinaryPrimitives.ReadUInt32BigEndian(headerBytes.AsSpan(0x344, 4)));
        Assert.Equal(0x12345678u, BinaryPrimitives.ReadUInt32BigEndian(headerBytes.AsSpan(0x360, 4)));
        Assert.Equal(0x55667788u, BinaryPrimitives.ReadUInt32BigEndian(headerBytes.AsSpan(0x354, 4)));
        Assert.True(data.Length > 0);
    }

    [Fact]
    public async Task OpenAsync_GeneratedGodReadsPayloadFromOriginalIsoAfterScanCreation()
    {
        using var temp = new TemporaryDirectory();
        var isoPath = WriteIso(temp.Path, "game.iso", 0x12345678, 0x55667788, 1, 1, 0x51);
        var cache = Path.Combine(temp.Path, "cache");

        using var library = await GameLibrary.OpenAsync(isoPath, null, null, cache,
            NullLogger.Instance);

        var data = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(
            "Content/0000000000000000/12345678/00007000/55667788.data/Data0000"));
        var payload = new byte[1];
        await data.ReadExactlyAsync(0x4000, payload);
        Assert.Equal(0x51, payload[0]);
    }

    [Fact]
    public async Task OpenAsync_ProjectsOriginalXboxWithNormalizedDiscMetadata()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        var xbe = CreateOriginalExecutable(0x56550022, "Original");
        WriteIso(isoRoot, "original.iso", 0, 0, 0, 0, 0x52,
            executableOverride: xbe, executableName: "default.xbe");

        using var library = await GameLibrary.OpenAsync(null, isoRoot, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var packagePath = "Content/0000000000000000/56550022/00005000/56550022";
        var header = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(packagePath));
        var data = Assert.IsAssignableFrom<VirtualFile>(
            library.Root.Find(packagePath + ".data/Data0000"));
        var headerBytes = new byte[0xB000];
        await header.ReadExactlyAsync(0, headerBytes);
        var game = Assert.Single(library.Games);

        Assert.Equal(packagePath, game.PackagePath);
        Assert.True(game.IsOriginalXbox);
        Assert.Null(library.Root.Find("Games"));
        Assert.NotNull(library.Root.Find("Content"));
        Assert.Equal(0x5000u, BinaryPrimitives.ReadUInt32BigEndian(headerBytes.AsSpan(0x344, 4)));
        Assert.Equal(0x56550022u, BinaryPrimitives.ReadUInt32BigEndian(headerBytes.AsSpan(0x360, 4)));
        Assert.Equal(new byte[] { 1, 1 }, headerBytes[0x366..0x368]);
        Assert.Equal(Enumerable.Repeat((byte)0xFF, 8), headerBytes[0x22C..0x234]);
        Assert.True(data.Length > 0);
    }

    [Fact]
    public async Task OpenAsync_AutomaticLibraryProjectsOriginalXboxAsGod()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        WriteIso(isoRoot, "original.iso", 0, 0, 0, 0, 0x52,
            executableOverride: CreateOriginalExecutable(0x56550022, "Original"), executableName: "default.xbe");

        using var library = await GameLibrary.OpenAsync(null, isoRoot, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        const string packagePath = "Content/0000000000000000/56550022/00005000/56550022";
        var selected = library.Root;
        Assert.Null(selected.Find("Games"));
        Assert.IsAssignableFrom<VirtualFile>(selected.Find(packagePath));
        Assert.Equal((byte)0x52, await ReadGodPayloadAsync(selected, packagePath));
        Assert.Equal(packagePath, Assert.Single(library.Volume.Games).PackagePath);
    }

    [Fact]
    public async Task OpenAsync_GodExportUsesFixedFourKilobyteGeometry()
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "automatic.iso", 0x11111111, 0x22222222, 1, 1, 0x53);

        using var library = await GameLibrary.OpenAsync(iso, null, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        Assert.Null(library.Root.Find("Games"));
        Assert.Single(library.Catalog);
        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(Assert.Single(library.Volume.Games).PackagePath));
        var disk = library.Disk;
        var mbr = new byte[512];
        var bpb = new byte[512];
        await disk.ReadExactlyAsync(0, mbr);
        var partitionLba = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(454));
        await disk.ReadExactlyAsync(partitionLba * 4096L, bpb);
        Assert.Equal(4096, disk.SectorBytes);
        Assert.Equal((ushort)4096, BinaryPrimitives.ReadUInt16LittleEndian(bpb.AsSpan(11)));
        Assert.Equal(Convert.ToUInt32(library.Snapshot[..8], 16), BinaryPrimitives.ReadUInt32LittleEndian(bpb.AsSpan(67)));
    }

    [Fact]
    public async Task OpenAsync_ImportedGodWinsACaseInsensitivePathAndOtherMediaStaysExposed()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        const uint titleId = 0x11111111;
        const uint mediaId = 0xAAAA0001;
        WriteIso(root, "iso-copy.iso", titleId, mediaId, 1, 1, 0x81);
        WriteExistingGod(root, "imports", mediaId.ToString("x8"), titleId, 0x7000, mediaId: mediaId);
        WriteIso(root, "independent.iso", titleId, 0xAAAA0002, 1, 1, 0x82);

        using var library = await GameLibrary.OpenAsync(null, root, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance,
            godRoot: root);

        Assert.Empty(library.Duplicates);
        Assert.Equal(2, library.Games.Count);
        Assert.Equal(2, library.Catalog.Count);
        var imported = Assert.Single(library.Catalog, game => game.Kind == "god");
        Assert.Single(library.Catalog, game => game.Source == "independent.iso");
        Assert.Equal(2, Assert.Single(library.GameGroups).Versions.Count);
        var importedPackagePath = Assert.Single(library.GodPackages).PackagePath;
        var generatedPackagePath = Assert.Single(library.Games,
            game => game.Source == "iso-copy.iso").PackagePath;
        Assert.NotEqual(importedPackagePath, generatedPackagePath);
        Assert.Equal(importedPackagePath, generatedPackagePath, StringComparer.OrdinalIgnoreCase);
        var excluded = Assert.Single(library.Excluded);
        Assert.Equal("iso-copy.iso", excluded.Source);
        Assert.Contains(imported.Source, excluded.Reason);
        Assert.Equal("independent.iso", Assert.Single(library.Volume.Games).Source);

        var importedData = Assert.IsAssignableFrom<VirtualFile>(
            library.Root.Find(importedPackagePath + ".data/Data0000"));
        var importedBytes = new byte[4];
        await importedData.ReadExactlyAsync(0, importedBytes);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, importedBytes);
        await AssertGodPayloadAsync(library.Root, 0xAAAA0002, 0x82);
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryCanonicalizesOnlyMatchingIdentityToImportedGod()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        var godRoot = Path.Combine(temp.Path, "imports");
        WriteIso(isoRoot, "matching.iso", 0x12345678, 0x55667788, 1, 1, 0x91);
        string packagePath;
        using (var generated = await GameLibrary.OpenAsync(null, isoRoot, null,
                   Path.Combine(temp.Path, "generate-cache"), NullLogger.Instance))
        {
            var game = Assert.Single(generated.Games);
            packagePath = game.PackagePath["Content/".Length..];
            await CopyGodPackageAsync(generated.Root, game.PackagePath, godRoot);
        }

        using var library = await GameLibrary.OpenAsync(null, isoRoot, null,
            Path.Combine(temp.Path, "auto-cache"), NullLogger.Instance,
            godRoot: godRoot);

        var duplicate = Assert.Single(library.Duplicates);
        var canonical = Assert.Single(library.Catalog);
        Assert.Equal("matching.iso", duplicate.Source);
        Assert.Equal("Content/" + packagePath + ".data", duplicate.CanonicalSource);
        Assert.Contains("identity", duplicate.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("god", canonical.Kind);
        Assert.Equal(duplicate.CanonicalSource, canonical.Source);
        var data = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(
            $"Content/{packagePath}.data/Data0000"));
        var payload = new byte[1];
        await data.ReadExactlyAsync(0x4000, payload);
        Assert.Equal(new byte[] { 0x91 }, payload);
    }

    [Fact]
    public async Task OpenAsync_GodVariantsWithDifferentDescriptorMetadataExposeTheFirstSource()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "gods");
        _ = WriteExistingGod(root, "first", "00000001", 0x12345678, 0x7000,
            mediaId: 0x55667788, version: 7);
        var second = WriteExistingGod(root, "second", "00000001", 0x12345678, 0x7000,
            mediaId: 0x55667788, version: 7);
        var changedHeader = await File.ReadAllBytesAsync(second.Header);
        changedHeader[0x37A] = 0x06;
        await File.WriteAllBytesAsync(second.Header, changedHeader);

        using var library = await GameLibrary.OpenAsync(null, null, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);

        Assert.Equal(2, library.GodPackages.Count);
        Assert.NotEqual(library.GodPackages[0].ContentIdentity, library.GodPackages[1].ContentIdentity);
        Assert.Empty(library.Duplicates);
        var exposed = Assert.Single(library.Catalog);
        Assert.StartsWith("first/", exposed.Source, StringComparison.Ordinal);
        var excluded = Assert.Single(library.Excluded);
        Assert.StartsWith("second/", excluded.Source, StringComparison.Ordinal);
        Assert.Contains(exposed.Source, excluded.Reason);
        var header = Assert.IsAssignableFrom<VirtualFile>(
            library.Root.Find(Assert.Single(library.Volume.GodPackages).PackagePath));
        var metadata = new byte[0x3ad];
        await header.ReadExactlyAsync(0, metadata);
        Assert.Equal((byte)0, metadata[0x37A]);
    }

    [Fact]
    public async Task OpenAsync_GroupsOnlyCompleteNativeGodDiscSets()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "gods");
        WriteExistingGod(root, "valid", "10000001", 0x12345678, 0x7000,
            mediaId: 0x10000001, version: 9, discNumber: 1, discCount: 2);
        WriteExistingGod(root, "valid", "10000002", 0x12345678, 0x7000,
            mediaId: 0x10000002, version: 9, discNumber: 2, discCount: 2);
        _ = WriteExistingGod(root, "duplicate-a", "20000001", 0x12345678, 0x7000,
            mediaId: 0x20000001, version: 10, discNumber: 1, discCount: 2);
        var distinctCopy = WriteExistingGod(root, "duplicate-b", "20000001", 0x12345678, 0x7000,
            mediaId: 0x20000001, version: 10, discNumber: 1, discCount: 2);
        var distinctHeader = await File.ReadAllBytesAsync(distinctCopy.Header);
        distinctHeader[0x37A] = 0x06;
        await File.WriteAllBytesAsync(distinctCopy.Header, distinctHeader);
        WriteExistingGod(root, "duplicate-disc2", "20000002", 0x12345678, 0x7000,
            mediaId: 0x20000002, version: 10, discNumber: 2, discCount: 2);
        WriteExistingGod(root, "zero-media", "00000000", 0x12345678, 0x7000,
            mediaId: 0, version: 11, discNumber: 1, discCount: 2);
        WriteExistingGod(root, "bad-number1", "30000001", 0x12345678, 0x7000,
            mediaId: 0x30000001, version: 12, discNumber: 0, discCount: 2);
        WriteExistingGod(root, "bad-number2", "30000002", 0x12345678, 0x7000,
            mediaId: 0x30000002, version: 12, discNumber: 2, discCount: 2);

        using var library = await GameLibrary.OpenAsync(null, null, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);

        // The second copy of disc 1 loses its package path, which leaves one complete set of version 10.
        Assert.Equal("duplicate-b/20000001.data", Assert.Single(library.Excluded).Source);
        Assert.Equal(7, library.Volume.GodPackages.Length);
        var group = Assert.Single(library.GameGroups);
        Assert.Equal(5, group.Versions.Count);
        foreach (var first in new[] { "valid/10000001.data", "duplicate-a/20000001.data" })
        {
            var set = Assert.Single(group.Versions, version => version.Discs.Any(disc => disc.Source == first));
            Assert.False(set.Ambiguous);
            Assert.Equal(2, set.Discs.Count);
        }
        var ambiguousSets = group.Versions.Where(version =>
            version.Discs.Any(disc => disc.Version >= 11)).ToArray();
        Assert.Equal(3, ambiguousSets.Length);
        Assert.All(ambiguousSets, version =>
        {
            Assert.True(version.Ambiguous);
            Assert.Single(version.Discs);
        });
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryExcludesZeroTitleId()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "zero-title.iso", 0, 0x20000001, 1, 1, 0x20);
        WriteIso(root, "valid.iso", 0x12345678, 0x20000002, 1, 1, 0x21);

        using var automatic = await GameLibrary.OpenAsync(null, root, null,
            Path.Combine(temp.Path, "auto-cache"), NullLogger.Instance);

        Assert.DoesNotContain(automatic.Catalog, game => game.Source == "zero-title.iso");
        Assert.Contains(automatic.Excluded, item => item.Source == "zero-title.iso" &&
            item.Reason.Contains("nonzero title ID", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("valid.iso", Assert.Single(automatic.Catalog).Source);
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryExposesCanonicalInstallDiscGOD()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        var godRoot = Path.Combine(temp.Path, "imports");
        WriteIsoWithContent(isoRoot, "Content Install Disc.iso", "one", 0x11111111, "Bonus");
        string packagePath;
        using (var generated = await GameLibrary.OpenAsync(null, isoRoot, null,
                   Path.Combine(temp.Path, "generate-cache"), NullLogger.Instance))
        {
            packagePath = Assert.Single(generated.Games).PackagePath;
            await CopyGodPackageAsync(generated.Root, packagePath, godRoot);
        }

        using var library = await GameLibrary.OpenAsync(null, isoRoot, null,
            Path.Combine(temp.Path, "auto-cache"), NullLogger.Instance,
            godRoot: godRoot);

        var canonical = Assert.Single(library.Catalog);
        Assert.Equal("god", canonical.Kind);
        Assert.Single(library.Duplicates);
        Assert.Single(library.GameGroups);
        Assert.NotNull(library.Root.Find(packagePath));
    }

    [Fact]
    public async Task OpenAsync_ConflictingVersionSetsExposeTheFirstSourceOfEachDisc()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "automatic.iso", 0x22222222, 0x30000001, 1, 1, 0x71);
        uint[] mediaIds = [0x10000001, 0x10000002];
        WriteDiscSetIso(root, "a1.iso", 0x11111111, mediaIds[0], 1, 1, mediaIds, payload: 0xA1);
        WriteDiscSetIso(root, "a2.iso", 0x11111111, mediaIds[1], 2, 1, mediaIds, payload: 0xA2);
        WriteDiscSetIso(root, "b1.iso", 0x11111111, mediaIds[0], 1, 2, mediaIds, payload: 0xB1);
        WriteDiscSetIso(root, "b2.iso", 0x11111111, mediaIds[1], 2, 2, mediaIds, payload: 0xB2);

        using var library = await GameLibrary.OpenAsync(null, root, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var automatic = Assert.Single(library.Catalog, game => game.Source == "automatic.iso");
        var automaticPackage = Assert.Single(library.Games, game => game.Source == automatic.Source).PackagePath;
        Assert.Equal(new[] { "b1.iso", "b2.iso" }, library.Excluded.Select(item => item.Source).Order());
        var group = Assert.Single(library.GameGroups, candidate => candidate.Key.EndsWith("11111111", StringComparison.Ordinal));
        var version = Assert.Single(group.Versions);
        Assert.Equal(new[] { "a1.iso", "a2.iso" }, version.Discs.Select(disc => disc.Source).Order());
        Assert.All(version.Discs, disc => Assert.Equal(1u, disc.Version));

        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(automaticPackage));
        await AssertGodPayloadAsync(library.Root, 0x10000001, 0xA1);
        await AssertGodPayloadAsync(library.Root, 0x10000002, 0xA2);
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryIncludesDistinctMediaVersionsAndProjectsEachPackage()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        const uint titleId = 0x11111111;
        WriteIso(root, "edition-a.iso", titleId, 0x10000001, 1, 1, 0xA1);
        WriteIso(root, "edition-b.iso", titleId, 0x10000002, 1, 1, 0xB2);

        using var library = await GameLibrary.OpenAsync(null, root, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var group = Assert.Single(library.GameGroups);
        Assert.Equal(2, group.Versions.Count);
        var editionA = Assert.Single(group.Versions,
            version => version.Discs[0].Source == "edition-a.iso");
        var editionB = Assert.Single(group.Versions,
            version => version.Discs[0].Source == "edition-b.iso");
        Assert.NotEqual(editionA.Discs[0].MediaId, editionB.Discs[0].MediaId);
        Assert.Empty(library.Excluded);
        Assert.Equal(2, library.Volume.Games.Length);

        var projection = library.Root;
        await AssertGodPayloadAsync(projection, 0x10000001, 0xA1);
        await AssertGodPayloadAsync(projection, 0x10000002, 0xB2);
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryReusesHashCacheForUnchangedFingerprintAndRebuildsAfterChange()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var iso = WriteIso(root, "cached.iso", 0x12345678, 0x55667788, 1, 1, 0x61);
        var cache = Path.Combine(temp.Path, "cache");

        using (await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance))
        {
        }
        var firstCache = Assert.Single(Directory.GetFiles(cache, "*.hashes"));

        using (await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance))
        {
        }
        Assert.Equal(firstCache, Assert.Single(Directory.GetFiles(cache, "*.hashes")));

        File.SetLastWriteTimeUtc(iso, FixedTime.AddMinutes(1));
        using (await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance))
        {
        }
        var caches = Directory.GetFiles(cache, "*.hashes");
        Assert.Equal(2, caches.Length);
        var changedCache = Assert.Single(caches, path =>
            !string.Equals(path, firstCache, StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(firstCache, changedCache);
    }

    [Fact]
    public async Task OpenAsync_MixedXboxLibrariesExposeOriginalAnd360GamesWithTheirOwnExecutables()
    {
        using var temp = new TemporaryDirectory();
        var xex = XexTitleFixtures.CreateExecutable(1, XexTitleFixtures.CreateXdbf((1, "Xbox 360 Game")),
            mediaId: 2);
        WriteIso(temp.Path, "360.iso", 1, 2, 1, 1, 0x31, executableOverride: xex);
        var xbe = CreateOriginalExecutable(0x56550022, "AvP: Extinction");
        WriteIso(temp.Path, "original.xiso.iso", 0, 0, 0, 0, 0x32,
            executableOverride: xbe, executableName: "default.xbe");

        using var library = await GameLibrary.OpenAsync(null, temp.Path, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        Assert.Empty(library.Excluded);
        Assert.Equal(2, library.Games.Count);
        var original = Assert.Single(library.Games, game => game.Source == "original.xiso.iso");
        Assert.Equal("AvP: Extinction", original.Title);
        Assert.True(original.IsOriginalXbox);
        Assert.Equal("Content/0000000000000000/56550022/00005000/56550022", original.PackagePath);
        Assert.Equal(xbe, await ReadGodExecutableAsync(library.Root, original.PackagePath, xbe.Length));
        Assert.Equal((byte)0x32, await ReadGodPayloadAsync(library.Root, original.PackagePath));
        var xbox360 = Assert.Single(library.Games, game => game.Source == "360.iso");
        Assert.Equal("Xbox 360 Game", xbox360.Title);
        Assert.False(xbox360.IsOriginalXbox);
        Assert.Equal("Content/0000000000000000/00000001/00007000/00000002", xbox360.PackagePath);
        Assert.Equal(xex, await ReadGodExecutableAsync(library.Root, xbox360.PackagePath, xex.Length));
    }

    [Fact]
    public async Task OpenAsync_OriginalCollisionsExposeTheFirstSource()
    {
        using var temp = new TemporaryDirectory();
        var xbe = CreateOriginalExecutable(0x12345678, "Original");
        WriteIso(temp.Path, "a.iso", 0, 0, 0, 0, 0x41, executableOverride: xbe, executableName: "default.xbe");
        WriteIso(temp.Path, "b.iso", 0, 0, 0, 0, 0x42, executableOverride: xbe, executableName: "default.xbe");
        using var library = await OpenRoot(temp.Path, Path.Combine(temp.Path, "cache"));

        Assert.Equal("b.iso", Assert.Single(library.Excluded).Source);
        Assert.Equal(2, library.Games.Count);
        const string expectedGodPath = "Content/0000000000000000/12345678/00005000/12345678";
        Assert.All(library.Games, game =>
        {
            Assert.Equal(expectedGodPath, game.PackagePath);
            Assert.Equal(expectedGodPath, game.PackagePath);
        });
        Assert.Empty(library.Duplicates);
        Assert.Equal("a.iso", Assert.Single(library.Volume.Games).Source);
        Assert.Equal("a.iso", Assert.Single(library.Catalog).Source);
        Assert.Equal((byte)0x41, await ReadGodPayloadAsync(library.Root, expectedGodPath));
    }

    [Fact]
    public async Task OpenAsync_ProjectsOnlyTheCanonicalCopyOfAnIdenticalOriginalXboxIso()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var xbe = CreateOriginalExecutable(0x12345678, "Original");
        WriteIso(root, "a.iso", 0, 0, 0, 0, 0x41, executableOverride: xbe, executableName: "default.xbe");
        WriteIso(root, "b.iso", 0, 0, 0, 0, 0x41, executableOverride: xbe, executableName: "default.xbe");

        using var library = await GameLibrary.OpenAsync(null, root, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        Assert.Equal(2, library.Games.Count);
        var game = Assert.Single(library.Volume.Games);
        Assert.Equal("a.iso", game.Source);
        Assert.Equal("Content/0000000000000000/12345678/00005000/12345678", game.PackagePath);
        Assert.Empty(library.Excluded);
        var duplicate = Assert.Single(library.Duplicates);
        Assert.Equal("b.iso", duplicate.Source);
        Assert.Equal(game.Source, duplicate.CanonicalSource);
        Assert.Equal("a.iso", Assert.Single(library.Catalog).Source);
        Assert.Equal((byte)0x41, await ReadGodPayloadAsync(library.Root, game.PackagePath));
    }

    [Fact]
    public async Task OpenAsync_RejectsInvalidOriginalExecutableWithoutAffectingValidGames()
    {
        using var temp = new TemporaryDirectory();
        WriteIso(temp.Path, "good.iso", 1, 2, 1, 1, 0x31);
        var xbe = CreateOriginalExecutable(0x12345678, "Invalid");
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x118), 0xFFFFFFFF);
        WriteIso(temp.Path, "invalid.iso", 0, 0, 0, 0, 0x32, executableOverride: xbe, executableName: "default.xbe");

        using var library = await OpenRoot(temp.Path, Path.Combine(temp.Path, "cache"));

        Assert.Equal("good.iso", Assert.Single(library.Games).Source);
        var excluded = Assert.Single(library.Excluded);
        Assert.Equal("invalid.iso", excluded.Source);
        Assert.Contains("certificate", excluded.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsync_SingleOriginalWithEmptyTitleUsesFilenameAndReportsWarning()
    {
        using var temp = new TemporaryDirectory();
        var xbe = CreateOriginalExecutable(0x12345678, "");
        var iso = WriteIso(temp.Path, "fallback.iso", 0, 0, 0, 0, 0x31,
            executableOverride: xbe, executableName: "default.xbe");

        using var library = await GameLibrary.OpenAsync(iso, null, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var game = Assert.Single(library.Games);
        Assert.Equal("fallback", game.Title);
        Assert.Equal("fallback", await ReadGodTitleAsync(library.Root, game.PackagePath));
        Assert.Contains(library.Warnings, warning => warning.Reason.Contains("XBE certificate has no title", StringComparison.Ordinal));
        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(library.Games[0].PackagePath));
    }

    [Fact]
    public async Task OpenAsync_RejectsOriginalCertificateExtendingBeyondExecutable()
    {
        using var temp = new TemporaryDirectory();
        var xbe = CreateOriginalExecutable(1, "Invalid");
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x180), 0x1000);
        var iso = WriteIso(temp.Path, "invalid.iso", 0, 0, 0, 0, 0x31,
            executableOverride: xbe, executableName: "default.xbe");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            GameLibrary.OpenAsync(iso, null, null, Path.Combine(temp.Path, "cache"), NullLogger.Instance));
        Assert.Contains("certificate is truncated", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsync_RecursiveLibraryPreservesSourcePathsDiscMetadataAndIndependentGodReads()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "first/disc.iso", 0x11111111, 0xAAAA0001, 1, 2, 0x31);
        WriteIso(root, "first/disc2.ISO", 0x11111111, 0xAAAA0002, 2, 2, 0x32);
        WriteIso(root, "second/disc.iso", 0x22222222, 0xBBBB0001, 1, 1, 0x33);
        File.WriteAllText(Path.Combine(root, "not-an-iso.txt"), "not an ISO");
        var cache = Path.Combine(temp.Path, "cache");

        using var library = await OpenRoot(root, cache);

        Assert.Empty(library.Excluded);
        Assert.Equal(3, library.Games.Count);
        var first = Assert.Single(library.Games, game => game.Source == "first/disc.iso");
        var secondDisc = Assert.Single(library.Games, game => game.Source == "first/disc2.ISO");
        var other = Assert.Single(library.Games, game => game.Source == "second/disc.iso");
        Assert.Equal("Content/0000000000000000/11111111/00007000/AAAA0001", first.PackagePath);
        Assert.Equal("Content/0000000000000000/11111111/00007000/AAAA0002", secondDisc.PackagePath);
        Assert.Equal("Content/0000000000000000/22222222/00007000/BBBB0001", other.PackagePath);
        Assert.Equal("11111111", first.TitleId);
        Assert.Equal("AAAA0001", first.MediaId);
        Assert.Equal((byte)1, first.DiscNumber);
        Assert.Equal((byte)2, first.DiscCount);
        Assert.Equal((byte)2, secondDisc.DiscNumber);
        Assert.Equal(new byte[] { 0x31, 0x32, 0x33 }, await Task.WhenAll(
            ReadGodPayloadAsync(library.Root, first.PackagePath),
            ReadGodPayloadAsync(library.Root, secondDisc.PackagePath),
            ReadGodPayloadAsync(library.Root, other.PackagePath)));
    }

    [Fact]
    public async Task OpenAsync_ExcludesBadImagesAndMissingXexWhileServingValidImage()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "good.iso", 1, 2, 1, 1, 0x45);
        Directory.CreateDirectory(Path.Combine(root, "bad"));
        File.WriteAllBytes(Path.Combine(root, "bad", "broken.iso"), new byte[128]);
        WriteIso(root, "bad/no-xex.iso", 3, 4, 1, 1, 0x46, missingXex: true);
        var logger = new RecordingLogger();

        using var library = await OpenRoot(root, Path.Combine(temp.Path, "cache"), logger: logger);

        var good = Assert.Single(library.Volume.Games);
        Assert.Equal("good.iso", good.Source);
        Assert.Equal((byte)0x45, await ReadGodPayloadAsync(library.Root, good.PackagePath));
        Assert.Equal(2, library.Excluded.Count);
        foreach (var path in new[] { "bad/broken.iso", "bad/no-xex.iso" })
        {
            var excluded = Assert.Single(library.Excluded, item => item.Source == path);
            Assert.False(string.IsNullOrWhiteSpace(excluded.Reason));
            Assert.Contains(logger.Warnings, warning => warning.Contains(Path.GetFileName(path),
                StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task OpenAsync_RejectsEmptyInvalidAndConflictingInputs()
    {
        using var temp = new TemporaryDirectory();
        var empty = Path.Combine(temp.Path, "empty");
        Directory.CreateDirectory(empty);
        var invalid = Path.Combine(temp.Path, "invalid");
        Directory.CreateDirectory(invalid);
        File.WriteAllBytes(Path.Combine(invalid, "bad.iso"), new byte[128]);
        var cache = Path.Combine(temp.Path, "cache");
        var missing = Path.Combine(temp.Path, "missing");
        var good = WriteIso(Path.Combine(temp.Path, "valid"), "good.iso", 1, 2, 1, 1, 0x40);

        var emptyError = await Assert.ThrowsAsync<InvalidDataException>(() => OpenRoot(empty, cache));
        Assert.Contains("No ISO", emptyError.Message, StringComparison.OrdinalIgnoreCase);
        var invalidError = await Assert.ThrowsAsync<InvalidDataException>(() => OpenRoot(invalid, cache));
        Assert.Contains("No supported ISO", invalidError.Message, StringComparison.OrdinalIgnoreCase);
        var missingError = await Assert.ThrowsAsync<DirectoryNotFoundException>(() => OpenRoot(missing, cache));
        Assert.Contains(missing, missingError.Message, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => OpenRoot(Path.Combine(invalid, "bad.iso"), cache));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GameLibrary.OpenAsync(Path.Combine(invalid, "bad.iso"), null, null, cache, NullLogger.Instance));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            GameLibrary.OpenAsync(good, Path.GetDirectoryName(good), null, cache, NullLogger.Instance));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            GameLibrary.OpenAsync(null, Path.GetDirectoryName(good), "Ambiguous", cache, NullLogger.Instance));
    }

    [Fact]
    public async Task OpenAsync_UsesEmbeddedDisplayTitleAndPreservesIsoPayloadInGeneratedGod()
    {
        using var temp = new TemporaryDirectory();
        const uint titleId = 0x10203040;
        const uint mediaId = 0xA0B0C0D0;
        var isoPath = WriteIso(temp.Path, "original-name.iso", titleId, mediaId, 1, 2, 0x5A,
            displayTitle: "Actual display title");
        var cache = Path.Combine(temp.Path, "cache");

        using var library = await GameLibrary.OpenAsync(
            isoPath, null, null, cache, NullLogger.Instance);

        var game = Assert.Single(library.Games);
        Assert.Equal("Actual display title", game.Title);
        Assert.Equal("Content/0000000000000000/10203040/00007000/A0B0C0D0", game.PackagePath);
        Assert.Equal(game.Title, await ReadGodTitleAsync(library.Root, game.PackagePath));
        Assert.Equal((byte)2, game.DiscCount);
        Assert.Empty(library.Excluded);
        Assert.Empty(library.Warnings);
        Assert.Equal((byte)0x5A, await ReadGodPayloadAsync(library.Root, game.PackagePath));
    }

    [Fact]
    public async Task OpenAsync_SingleIsoTitleOverrideUpdatesCatalogAndGodHeader()
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "disc.iso", 0x12345678, 0xABCDEF01, 1, 1, 0x5A,
            displayTitle: "Embedded title");

        using var library = await GameLibrary.OpenAsync(
            iso, null, "Manual title", Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var game = Assert.Single(library.Games);
        Assert.Equal("Manual title", game.Title);
        Assert.Equal("Content/0000000000000000/12345678/00007000/ABCDEF01", game.PackagePath);
        Assert.Equal("Manual title", await ReadGodTitleAsync(library.Root, game.PackagePath));
        Assert.Equal((byte)0x5A, await ReadGodPayloadAsync(library.Root, game.PackagePath));
        Assert.Empty(library.Warnings);
    }

    [Fact]
    public async Task OpenAsync_EncryptedLzxTitleIsInGodHeaderWithoutChangingExecutableBytes()
    {
        using var temp = new TemporaryDirectory();
        const string title = "Synthetic café 世界";
        var executable = XexTitleFixtures.CreateProtectedExecutable(title, compression: 2);
        var iso = WriteIso(temp.Path, "unrelated-filename.iso", XexTitleFixtures.DefaultTitleId,
            XexTitleFixtures.DefaultMediaId, 2, 3, 0x83, executableOverride: executable);
        var cache = Path.Combine(temp.Path, "cache");

        using var library = await GameLibrary.OpenAsync(
            iso, null, null, cache, NullLogger.Instance);

        var game = Assert.Single(library.Games);
        Assert.Equal(title, game.Title);
        Assert.Equal("Content/0000000000000000/A1B2C3D4/00007000/11223344", game.PackagePath);
        Assert.Equal(title, await ReadGodTitleAsync(library.Root, game.PackagePath));
        Assert.Equal((byte)0x83, await ReadGodPayloadAsync(library.Root, game.PackagePath));
        Assert.Equal(executable, await ReadGodExecutableAsync(library.Root, game.PackagePath, executable.Length));
        Assert.Empty(library.Warnings);
        Assert.Empty(library.Excluded);
    }

    [Fact]
    public async Task OpenAsync_MissingTitleMetadataFallsBackAndReportsLoggerAndLibraryWarning()
    {
        using var temp = new TemporaryDirectory();
        var isoPath = WriteIso(temp.Path, "filename fallback.iso", 1, 2, 1, 1, 0x5B);
        var logger = new RecordingLogger();

        using var library = await GameLibrary.OpenAsync(
            isoPath, null, null, Path.Combine(temp.Path, "cache"), logger);

        var game = Assert.Single(library.Games);
        Assert.Equal("filename fallback", game.Title);
        Assert.Equal("filename fallback", await ReadGodTitleAsync(library.Root, game.PackagePath));
        var warning = Assert.Single(library.Warnings);
        Assert.Equal("filename fallback.iso", warning.Source);
        Assert.Contains("filename", warning.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logger.Warnings, message => message.Contains("filename fallback.iso", StringComparison.Ordinal));
        Assert.Empty(library.Excluded);
    }

    [Theory]
    [InlineData("A/B:C*D?E\"F<G>H|I\nZ", "A/B:C*D?E\"F<G>H|I\nZ")]
    [InlineData(" . ", ".")]
    public async Task OpenAsync_KeepsDisplayTextSeparateFromFatPath(string displayTitle, string expectedTitle)
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "sanitize.iso", 0x01020304, 0x05060708, 1, 1, 0x5C,
            displayTitle: displayTitle);

        using var library = await GameLibrary.OpenAsync(
            iso, null, null, Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var game = Assert.Single(library.Games);
        Assert.Equal(expectedTitle, game.Title);
        Assert.Equal(expectedTitle, await ReadGodTitleAsync(library.Root, game.PackagePath));
        Assert.Equal("Content/0000000000000000/01020304/00007000/05060708", game.PackagePath);
        Assert.Empty(library.Warnings);
    }

    [Fact]
    public async Task OpenAsync_TruncatesGodTitleAtRuneBoundaryAndAllowsExactly63Utf16Units()
    {
        using var temp = new TemporaryDirectory();
        var longTitle = new string('A', 62) + "😀";
        var exactTitle = new string('B', 61) + "😀";
        WriteIso(temp.Path, "one.iso", 1, 11, 1, 1, 0x5D, displayTitle: longTitle);
        WriteIso(temp.Path, "two.iso", 2, 12, 1, 1, 0x5E, displayTitle: exactTitle);

        using var library = await GameLibrary.OpenAsync(
            null, temp.Path, null, Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var first = Assert.Single(library.Games, game => game.Source == "one.iso");
        var second = Assert.Single(library.Games, game => game.Source == "two.iso");
        Assert.Equal(longTitle, first.Title);
        Assert.Equal(exactTitle, second.Title);
        Assert.Equal(new string('A', 62), await ReadGodTitleAsync(library.Root, first.PackagePath));
        Assert.Equal(exactTitle, await ReadGodTitleAsync(library.Root, second.PackagePath));
        var warning = Assert.Single(library.Warnings);
        Assert.Equal("one.iso", warning.Source);
        Assert.Contains("GOD header display title truncated", warning.Reason);
    }

    [Fact]
    public async Task OpenAsync_PreservesUnspecifiedDiscMetadataAndFullCatalogTitleWhenGeneratingGod()
    {
        using var temp = new TemporaryDirectory();
        string title = new string('T', 62) + "😀";
        WriteIso(temp.Path, "long-title.iso", 0x12345678, 0x55667788, 0, 0, 0x5F,
            displayTitle: title);

        using var library = await GameLibrary.OpenAsync(null, temp.Path, null,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var game = Assert.Single(library.Catalog);
        Assert.Equal(title, game.Title);
        Assert.Equal((byte)0, game.DiscNumber);
        Assert.Equal((byte)0, game.DiscCount);
        var header = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(Assert.Single(library.Games).PackagePath));
        var discMetadata = new byte[2];
        await header.ReadExactlyAsync(0x366, discMetadata);
        Assert.Equal(new byte[] { 0, 0 }, discMetadata);
        Assert.Contains(library.Warnings, warning => warning.Source == "long-title.iso" &&
            warning.Reason == "Disc number and count are unspecified (0/0); preserving the original metadata in the GOD header.");
        Assert.Contains(library.Warnings, warning => warning.Source == "long-title.iso" &&
            warning.Reason == "GOD header display title truncated to fit its UTF-16 field; the catalog retains the full title.");
    }

    [Fact]
    public async Task OpenAsync_SameMediaDiscsExposeTheFirstDiscWithItsOwnMetadataAndPayload()
    {
        using var temp = new TemporaryDirectory();
        WriteIso(temp.Path, "disc-one.iso", 7, 9, 1, 2, 0x61, displayTitle: "Multi Disc");
        WriteIso(temp.Path, "disc-two.iso", 7, 9, 2, 2, 0x62, displayTitle: "Multi Disc");
        WriteIso(temp.Path, "other-media.iso", 7, 10, 1, 1, 0x63, displayTitle: "Multi Disc");

        using var library = await GameLibrary.OpenAsync(
            null, temp.Path, null, Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        Assert.Equal(3, library.Games.Count);
        const string sharedPath = "Content/0000000000000000/00000007/00007000/00000009";
        Assert.Equal(new[] { "disc-one.iso", "other-media.iso" },
            library.Volume.Games.Select(game => game.Source).Order());
        var other = Assert.Single(library.Volume.Games, game => game.Source == "other-media.iso");
        Assert.Equal("Content/0000000000000000/00000007/00007000/0000000A", other.PackagePath);
        Assert.Equal((byte)0x63, await ReadGodPayloadAsync(library.Root, other.PackagePath));

        var excluded = Assert.Single(library.Excluded);
        Assert.Equal("disc-two.iso", excluded.Source);
        Assert.Contains("disc-one.iso", excluded.Reason);
        var header = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(sharedPath));
        var metadata = new byte[2];
        await header.ReadExactlyAsync(0x366, metadata);
        Assert.Equal(new byte[] { 1, 2 }, metadata);
        Assert.Equal((byte)0x61, await ReadGodPayloadAsync(library.Root, sharedPath));
    }

    [Theory]
    [InlineData(0u, (byte)1, (byte)1)]
    [InlineData(2u, (byte)0, (byte)0)]
    public async Task OpenAsync_AcceptsZeroMediaIdOrUnspecifiedDiscPair(uint mediaId, byte discNumber, byte discCount)
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "unrelated.iso", 1, mediaId, discNumber, discCount, 0x64,
            displayTitle: "Optional");

        using var library = await GameLibrary.OpenAsync(
            iso, null, null, Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var game = Assert.Single(library.Games);
        Assert.Equal($"Content/0000000000000000/00000001/00007000/{mediaId:X8}", game.PackagePath);
        var listed = Assert.Single(library.Catalog);
        Assert.Equal(mediaId == 0 ? null : "00000002", listed.MediaId);
        Assert.Equal(discNumber, listed.DiscNumber);
        Assert.Equal(discCount, listed.DiscCount);
        Assert.Equal((byte)0x64, await ReadGodPayloadAsync(library.Root, game.PackagePath));
    }

    [Theory]
    [InlineData(0u, (byte)1, (byte)1)]
    [InlineData(2u, (byte)1, (byte)1)]
    [InlineData(0u, (byte)2, (byte)3)]
    public async Task OpenAsync_SingleIsoRejectsMissingTitleId(uint mediaId, byte discNumber, byte discCount)
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "zero-title.iso", 0, mediaId, discNumber, discCount, 0x64,
            displayTitle: "Optional");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            GameLibrary.OpenAsync(iso, null, null, Path.Combine(temp.Path, "cache"), NullLogger.Instance));
        Assert.Contains("nonzero title ID", error.Message);
    }

    [Theory]
    [InlineData((byte)1, (byte)0)]
    [InlineData((byte)0, (byte)2)]
    public async Task OpenAsync_SingleIsoRejectsPartiallySpecifiedDiscPair(byte discNumber, byte discCount)
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "bad-disc.iso", 1, 2, discNumber, discCount, 0x64);

        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            GameLibrary.OpenAsync(iso, null, null, Path.Combine(temp.Path, "cache"), NullLogger.Instance));
        Assert.Equal("metadata", error.ParamName);
    }

    [Fact]
    public async Task OpenAsync_SameGodPathVariantsExposeTheFirstSourceWithStablePaths()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "01-exact.iso", 1, 11, 1, 1, 0x71, displayTitle: "Exact");
        WriteIso(root, "02-exact.iso", 1, 11, 1, 1, 0x72, displayTitle: "Exact");
        WriteIso(root, "07-exact.iso", 1, 11, 1, 1, 0x77, displayTitle: "Exact");
        WriteIso(root, "03-slash.iso", 2, 22, 1, 1, 0x73, displayTitle: "A/B");
        WriteIso(root, "04-question.iso", 2, 22, 1, 1, 0x74, displayTitle: "A?B");
        WriteIso(root, "05-lower.iso", 3, 33, 1, 1, 0x75, displayTitle: "same");
        WriteIso(root, "06-upper.iso", 3, 33, 1, 1, 0x76, displayTitle: "SAME");
        var cache = Path.Combine(temp.Path, "cache");
        var expected = new[]
        {
            ("01-exact.iso", "Exact", "00000001/00007000/0000000B", (byte)0x71),
            ("02-exact.iso", "Exact", "00000001/00007000/0000000B", (byte)0x72),
            ("07-exact.iso", "Exact", "00000001/00007000/0000000B", (byte)0x77),
            ("03-slash.iso", "A/B", "00000002/00007000/00000016", (byte)0x73),
            ("04-question.iso", "A?B", "00000002/00007000/00000016", (byte)0x74),
            ("05-lower.iso", "same", "00000003/00007000/00000021", (byte)0x75),
            ("06-upper.iso", "SAME", "00000003/00007000/00000021", (byte)0x76)
        };

        string snapshot;
        using (var library = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance))
        {
            string[] exposed = ["01-exact.iso", "03-slash.iso", "05-lower.iso"];
            Assert.Empty(library.Duplicates);
            Assert.Equal(expected.Length, library.Games.Count);
            Assert.Equal(exposed, library.Catalog.Select(game => game.Source).Order(StringComparer.Ordinal));
            Assert.Equal(expected.Select(item => item.Item1).Except(exposed).Order(StringComparer.Ordinal),
                library.Excluded.Select(item => item.Source).Order(StringComparer.Ordinal));
            foreach (var (source, title, relativePath, payload) in expected.Where(item => exposed.Contains(item.Item1)))
            {
                var game = Assert.Single(library.Catalog, candidate => candidate.Source == source);
                var projected = library.Root;
                var package = $"Content/0000000000000000/{relativePath}";
                Assert.Equal(title, game.Title);
                Assert.Equal(title, await ReadGodTitleAsync(projected, package));
                Assert.Equal(payload, await ReadGodPayloadAsync(projected, package));
            }
            snapshot = library.Snapshot;
        }

        using var repeated = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance);
        Assert.Equal(snapshot, repeated.Snapshot);
        foreach (var (source, _, relativePath, _) in expected)
            Assert.Equal($"Content/0000000000000000/{relativePath}",
                Assert.Single(repeated.Games, game => game.Source == source).PackagePath);
    }

    [Fact]
    public async Task OpenAsync_MetadataSnapshotAndLayoutAreStable()
    {
        using var temp = new TemporaryDirectory();
        var relativePath = "ISOs/Snapshot Title [11112222][33334444]";
        var root = Path.Combine(temp.Path, "library-root");
        WriteIso(root, relativePath + ".iso", 0x11112222, 0x33334444, 1, 1, 0x77,
            displayTitle: "Snapshot Title");
        var cache = Path.Combine(temp.Path, "cache");

        string metadataSnapshot;
        string metadataPath;
        using (var metadata = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance))
        {
            metadataSnapshot = metadata.Snapshot;
            metadataPath = Assert.Single(metadata.Games).PackagePath;
        }
        using var repeated = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance);
        Assert.Equal(metadataPath, Assert.Single(repeated.Games).PackagePath);
        Assert.Equal(metadataSnapshot, repeated.Snapshot);
    }

    [Fact]
    public async Task OpenAsync_ConflictingGodVariantsKeepSeparateHashCaches()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "a.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x81, displayTitle: "Same GOD identity");
        WriteIso(root, "b.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x82, displayTitle: "Same GOD identity");
        var cache = Path.Combine(temp.Path, "cache");

        string[] caches;
        using (var library = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance))
        {
            Assert.Equal(2, library.Games.Count);
            Assert.Equal("b.iso", Assert.Single(library.Excluded).Source);
            Assert.Equal("a.iso", Assert.Single(library.Volume.Games).Source);
            caches = Directory.GetFiles(cache, "*.hashes").Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(2, caches.Length);
        }

        using var reopened = await OpenRoot(root, cache);
        Assert.Equal(caches, Directory.GetFiles(cache, "*.hashes").Order(StringComparer.Ordinal));
        Assert.Equal("a.iso", Assert.Single(reopened.Catalog).Source);
        await AssertGodPayloadAsync(reopened.Root, 0xAAAA0001, 0x81);
    }

    [Fact]
    public async Task OpenAsync_SingleIsoHonorsDefaultAndOverrideTitlesAndDirectoryCardinality()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var iso = WriteIso(root, "original.iso", 1, 2, 1, 1, 0x56);
        var cache = Path.Combine(temp.Path, "cache");
        using (var library = await GameLibrary.OpenAsync(iso, null, null, cache, NullLogger.Instance))
        {
            var game = Assert.Single(library.Volume.Games);
            Assert.Equal("original", game.Title);
            Assert.Equal("original", await ReadGodTitleAsync(library.Root, game.PackagePath));
            Assert.Equal((byte)0x56, await ReadGodPayloadAsync(library.Root, game.PackagePath));
        }
        using (var library = await GameLibrary.OpenAsync(root, null, "Custom", cache, NullLogger.Instance))
        {
            var game = Assert.Single(library.Volume.Games);
            Assert.Equal("Custom", game.Title);
            Assert.Equal("Custom", await ReadGodTitleAsync(library.Root, game.PackagePath));
            Assert.Equal((byte)0x56, await ReadGodPayloadAsync(library.Root, game.PackagePath));
        }
        var empty = Path.Combine(temp.Path, "empty");
        Directory.CreateDirectory(empty);
        WriteIso(empty, "nested/only.iso", 3, 4, 1, 1, 0x57);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GameLibrary.OpenAsync(empty, null, null, cache, NullLogger.Instance));
        WriteIso(root, "another.iso", 3, 4, 1, 1, 0x57);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            GameLibrary.OpenAsync(root, null, null, cache, NullLogger.Instance));
        // The title is only displayed; it names no file or directory, so any text will do.
        using (var library = await GameLibrary.OpenAsync(iso, null, "Part 1/2", cache, NullLogger.Instance))
        {
            var game = Assert.Single(library.Volume.Games);
            Assert.Equal("Part 1/2", game.Title);
            Assert.Equal("Part 1/2", await ReadGodTitleAsync(library.Root, game.PackagePath));
        }
    }

    [Fact]
    public async Task OpenAsync_SnapshotIsStableAcrossCreationOrderAndChangesWithMembershipAndMetadata()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var cache = Path.Combine(temp.Path, "cache");
        var b = WriteIso(root, "b.iso", 2, 3, 1, 1, 0x62);
        var a = WriteIso(root, "a.iso", 1, 2, 1, 1, 0x61);
        string original;
        using (var library = await OpenRoot(root, cache))
        {
            original = library.Snapshot;
            Assert.Matches("^[0-9a-fA-F]{24}$", original);
        }
        File.Delete(a);
        File.Delete(b);
        WriteIso(root, "a.iso", 1, 2, 1, 1, 0x61);
        WriteIso(root, "b.iso", 2, 3, 1, 1, 0x62);
        using (var reordered = await OpenRoot(root, cache))
            Assert.Equal(original, reordered.Snapshot);
        WriteIso(root, "c.iso", 3, 4, 1, 1, 0x63);
        string added;
        using (var expanded = await OpenRoot(root, cache))
        {
            added = expanded.Snapshot;
            Assert.NotEqual(original, added);
        }
        File.SetLastWriteTimeUtc(a, FixedTime.AddMinutes(2));
        using var changed = await OpenRoot(root, cache);
        Assert.NotEqual(added, changed.Snapshot);
    }

    [Fact]
    public async Task OpenAsync_SnapshotChangesWithTitleButNotWithTheCacheDirectory()
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "game.iso", 1, 2, 1, 1, 0x71);
        var cache = Path.Combine(temp.Path, "cache");
        string baseline;
        using (var library = await GameLibrary.OpenAsync(iso, null, "One", cache, NullLogger.Instance))
            baseline = library.Snapshot;
        using (var renamed = await GameLibrary.OpenAsync(iso, null, "Two", cache, NullLogger.Instance))
            Assert.NotEqual(baseline, renamed.Snapshot);
        using var otherCache = await GameLibrary.OpenAsync(iso, null, "One",
            Path.Combine(temp.Path, "other-cache"), NullLogger.Instance);
        Assert.Equal(baseline, otherCache.Snapshot);
    }

    [Fact]
    public async Task OpenAsync_MergesGodPackagesAndReleasesSourceAndCacheHandlesOnDispose()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var one = WriteIso(root, "one.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x81);
        var two = WriteIso(root, "two.iso", 0x22222222, 0xBBBB0002, 1, 1, 0x82);
        var cache = Path.Combine(temp.Path, "cache");
        var library = await OpenRoot(root, cache);
        try
        {
            Assert.Empty(library.Excluded);
            Assert.Equal(2, library.Games.Count);
            foreach (var path in new[] {
                "Content/0000000000000000/11111111/00007000/AAAA0001",
                "Content/0000000000000000/22222222/00007000/BBBB0002" })
            {
                Assert.Contains(library.Games, game => game.PackagePath == path);
                var header = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(path));
                var magic = new byte[4];
                await header.ReadExactlyAsync(0, magic);
                Assert.Equal("LIVE", Encoding.ASCII.GetString(magic));
            }
            var caches = Directory.GetFiles(cache, "*.hashes").Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(2, caches.Length);
            var file = GetGodData(library.Root, "Content/0000000000000000/11111111/00007000/AAAA0001");
            var payload = new byte[1];
            await file.ReadExactlyAsync(0x4000, payload);
            Assert.Equal(new byte[] { 0x81 }, payload);
            library.Dispose();
            Assert.Equal(caches, Directory.GetFiles(cache, "*.hashes").Order(StringComparer.Ordinal));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await file.ReadExactlyAsync(0x4000, payload));
            foreach (var path in caches.Concat([one, two]))
            {
                using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
        }
        finally
        {
            library.Dispose();
        }
    }

    [Fact]
    public async Task OpenAsync_DeduplicatesIdenticalGodContentInsteadOfRequiringAChoice()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "a.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x91);
        WriteIso(root, "b.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x91);
        using var library = await OpenRoot(root, Path.Combine(temp.Path, "cache"));

        Assert.Empty(library.Excluded.Select(e => e.Source + "|" + e.Reason));
        var duplicate = Assert.Single(library.Duplicates);
        Assert.Equal("b.iso", duplicate.Source);
        Assert.Equal("a.iso", duplicate.CanonicalSource);
        Assert.Single(Assert.Single(library.GameGroups).Versions);
        Assert.Equal("a.iso", Assert.Single(library.Volume.Games).Source);
        await AssertGodPayloadAsync(library.Root, 0xAAAA0001, 0x91);
    }

    [Fact]
    public async Task OpenAsync_VolumeIncludesEveryGameAndEveryContentPackage()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteMixedLibraryFixtures(root);

        using var library = await OpenMixedLibrary(root, Path.Combine(temp.Path, "cache"));
        Assert.Empty(library.Excluded);
        Assert.Equal(3, library.Catalog.Count);
        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(Assert.Single(library.Volume.Games).PackagePath));
        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(Assert.Single(library.Volume.GodPackages).PackagePath));
        // Add-ons are exposed whether or not the game they belong to is in the library.
        Assert.Equal(new[] { "addons/matching-addon", "addons/unmatched-addon", "arcade/arcadefile" },
            library.Volume.ContentPackages.Select(package => package.Source).Order(StringComparer.Ordinal));
        Assert.IsAssignableFrom<VirtualFile>(
            library.Root.Find("Content/0000000000000000/33333333/00000002/unmatched-addon"));
    }

    [Fact]
    public async Task OpenAsync_CatalogUsesStableIdsForIsoGodAndArcadeContent()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteMixedLibraryFixtures(root);

        using var library = await OpenMixedLibrary(root, Path.Combine(temp.Path, "cache"));

        Assert.Collection(library.Catalog,
            game =>
            {
                Assert.Equal("224591106b12e3d0122e6a89", game.Id);
                Assert.Equal("iso", game.Kind);
                Assert.Equal("xbox", game.Title);
                Assert.Equal("11111111", game.TitleId);
                Assert.Equal("xbox.iso", game.Source);
            },
            game =>
            {
                Assert.Equal("375d53afae0a886857fdacd5", game.Id);
                Assert.Equal("god", game.Kind);
                Assert.Equal("legacy.data", game.Title);
                Assert.Equal("22222222", game.TitleId);
                Assert.Equal("imports/legacy.data", game.Source);
            },
            game =>
            {
                Assert.Equal("b34ea81f598239c2a3ee7231", game.Id);
                Assert.Equal("content", game.Kind);
                Assert.Equal("arcadefile", game.Title);
                Assert.Equal("11111111", game.TitleId);
                Assert.Equal("arcade/arcadefile", game.Source);
            });
        Assert.DoesNotContain(library.Catalog, game => game.Source.EndsWith("matching-addon", StringComparison.Ordinal));
        Assert.DoesNotContain(library.Catalog, game => game.Source.EndsWith("unmatched-addon", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PackageDisplayMetadata_ReadsLocalTextAndThumbnailAndIgnoresInvalidImage()
    {
        byte[] png = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2];
        var bytes = new byte[0x171a + png.Length];
        "LIVE"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x340), (uint)bytes.Length);
        Encoding.BigEndianUnicode.GetBytes("Example").CopyTo(bytes, 0x411);
        Encoding.BigEndianUnicode.GetBytes("Description").CopyTo(bytes, 0xd11);
        Encoding.BigEndianUnicode.GetBytes("Publisher").CopyTo(bytes, 0x1611);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x354), 0x12345678);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x358), 0x01020304);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x1712), (uint)png.Length);
        bytes[0x366] = 2;
        bytes[0x367] = 3;
        png.CopyTo(bytes, 0x171a);
        var file = new MemoryVirtualFile("package", bytes, DateTimeOffset.UnixEpoch);

        var display = await PackageDisplayMetadata.ReadAsync(file, CancellationToken.None);
        Assert.NotNull(display);
        Assert.Equal("Example", display.Name);
        Assert.Equal("Description", display.Description);
        Assert.Equal("Publisher", display.Publisher);
        Assert.Equal("12345678", display.MediaId);
        Assert.Equal(0x01020304u, display.Version);
        Assert.Equal((byte)2, display.DiscNumber);
        Assert.Equal((byte)3, display.DiscCount);
        Assert.Equal(png, display.Icon);

        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x1712), 65537);
        display = await PackageDisplayMetadata.ReadAsync(file, CancellationToken.None);
        Assert.Equal("Example", display?.Name);
        Assert.Null(display?.Icon);
    }

    [Fact]
    public async Task OpenAsync_OriginalXboxCatalogIncludesCertificateRegionAndRating()
    {
        using var temp = new TemporaryDirectory();
        var executable = new byte[0x240];
        CreateOriginalExecutable(0x12345678, "Original").CopyTo(executable, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(executable.AsSpan(0x180), 0xb0);
        BinaryPrimitives.WriteUInt32LittleEndian(executable.AsSpan(0x220), 5);
        BinaryPrimitives.WriteUInt32LittleEndian(executable.AsSpan(0x224), 3);
        WriteIso(temp.Path, "original.iso", 0, 0, 0, 0, 0x41,
            executableOverride: executable, executableName: "default.xbe");

        using var library = await OpenMixedLibrary(temp.Path, Path.Combine(temp.Path, "cache"));

        var game = Assert.Single(library.Catalog);
        Assert.Equal("Original Xbox", game.Platform);
        Assert.Equal("NTSC-U, PAL", game.Region);
        Assert.Equal("T", game.Rating);
        Assert.True(game.SourceBytes > 0);
    }

    [Fact]
    public async Task OpenAsync_IsoContentWarnsForDuplicatesAndInvalidHeaders()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteIso(root, "game.iso", 0x11111111, 1, 1, 1, 0x31);
        WriteContentPackage(root, "loose", "duplicate", 0x11111111, 2);
        WriteIsoWithContent(root, "duplicate.iso", "duplicate", 0x11111111, "ISO copy");
        WriteIsoWithContent(root, "invalid.iso", "invalid", 0, "Invalid");
        using var library = await OpenMixedLibrary(root, Path.Combine(temp.Path, "cache"));
        var game = Assert.Single(library.Catalog, item => item.Source == "game.iso");
        Assert.Equal("loose/duplicate", Assert.Single(game.AvailableContent).Source);
        Assert.Contains(library.Warnings, warning => warning.Source.StartsWith("duplicate.iso!/", StringComparison.Ordinal)
            && warning.Reason.Contains("Duplicate content package path", StringComparison.Ordinal));
        Assert.Contains(library.Warnings, warning => warning.Source.StartsWith("invalid.iso!/", StringComparison.Ordinal)
            && warning.Reason.Contains("invalid or unsupported", StringComparison.Ordinal));
        var projected = Assert.IsAssignableFrom<VirtualFile>(library.Root
            .Find("Content/0000000000000000/11111111/00000002/duplicate"));
        var signature = new byte[4];
        await projected.ReadExactlyAsync(0, signature);
        Assert.Equal("LIVE", Encoding.ASCII.GetString(signature));

        var html = LibraryPageHtml.Render(new LibraryHost(library), "nonce", [], discovers: true, piSetupToken: "csrf");
        Assert.Contains($"<summary>Library warnings ({library.Warnings.Count})</summary>", html);
        Assert.Contains("Duplicate content package path", html);
        Assert.Contains("invalid or unsupported STFS metadata", html);
    }
}
