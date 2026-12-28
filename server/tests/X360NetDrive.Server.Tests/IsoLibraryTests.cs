using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Fat;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Http;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Tests;

public sealed class IsoLibraryTests
{
    [Fact]
    public void LibraryCapacity_SplitsWholeItemsInAlphabeticalSourceOrder()
    {
        var root = new VirtualDirectory("", DateTimeOffset.UnixEpoch);
        var games = new VirtualDirectory("Games", DateTimeOffset.UnixEpoch);
        var content = new VirtualDirectory("Content", DateTimeOffset.UnixEpoch);
        root.Add(games);
        root.Add(content);
        var iso = new VirtualDirectory("IsoGame", DateTimeOffset.UnixEpoch);
        iso.Add(new SparseVirtualFile("default.xex", 1024L * 1024 * 1024));
        games.Add(iso);
        content.Add(new SparseVirtualFile("arcade", 1536L * 1024 * 1024));
        content.Add(new SparseVirtualFile("god", 4096));
        var parts = new VirtualDirectory("god.data", DateTimeOffset.UnixEpoch);
        parts.Add(new SparseVirtualFile("Data0000", 1024L * 1024 * 1024));
        content.Add(parts);
        content.Add(new SparseVirtualFile("small", 1));
        var items = new[]
        {
            new LibraryItem("d-small", "content", 1, ["Content/small"]),
            new LibraryItem("c-god", "god", 0, ["Content/god", "Content/god.data"]),
            new LibraryItem("b-iso", "iso", 0, ["Games/IsoGame"]),
            new LibraryItem("a-arcade", "content", 0, ["Content/arcade"])
        };

        var volumes = LibraryCapacity.Split(root, items, 3L * 1024 * 1024 * 1024);
        Assert.Equal(2, volumes.Length);
        Assert.Equal(new[] { "a-arcade", "b-iso" }, volumes[0].Items.Select(item => item.Source));
        Assert.Equal(new[] { "c-god", "d-small" }, volumes[1].Items.Select(item => item.Source));
        Assert.NotNull(volumes[0].Root.Find("Content/arcade"));
        Assert.NotNull(volumes[0].Root.Find("Games/IsoGame/default.xex"));
        Assert.Null(volumes[0].Root.Find("Content/god"));
        Assert.Null(volumes[0].Root.Find("Content/god.data"));
        Assert.NotNull(volumes[1].Root.Find("Content/god"));
        Assert.NotNull(volumes[1].Root.Find("Content/god.data/Data0000"));
        Assert.NotNull(volumes[1].Root.Find("Content/small"));
        var exact = new Fat32Disk(volumes[0].Root).Length;
        Assert.Equal(2, LibraryCapacity.Split(root, items, exact)[0].Items.Length);
        Assert.Single(LibraryCapacity.Split(root, items, exact - Fat32Disk.SectorSize)[0].Items);
        Assert.Single(LibraryCapacity.Split(root, items, Fat32Disk.MaximumDiskBytes));
        Assert.Contains("maximum of 1", Assert.Throws<InvalidDataException>(() =>
            LibraryCapacity.Split(root, items, 3L * 1024 * 1024 * 1024, 1)).Message);
        Assert.Contains("a-arcade", Assert.Throws<InvalidDataException>(() =>
            LibraryCapacity.Split(root, items, 1024)).Message);
    }

    [Fact]
    public void LibraryCapacity_AllowsSevenVolumesAndRejectsAnEighth()
    {
        var root = new VirtualDirectory("", DateTimeOffset.UnixEpoch);
        var games = new VirtualDirectory("Games", DateTimeOffset.UnixEpoch);
        root.Add(games);
        var items = new List<LibraryItem>();
        for (var index = 0; index < 8; index++)
        {
            var name = $"game{index}";
            var game = new VirtualDirectory(name, DateTimeOffset.UnixEpoch);
            game.Add(new SparseVirtualFile("default.xex", 1536L * 1024 * 1024));
            games.Add(game);
            items.Add(new LibraryItem(name, "iso", index, [$"Games/{name}"]));
        }
        const long capacity = 3L * 1024 * 1024 * 1024;
        var seven = LibraryCapacity.Split(root, items.Take(7), capacity);
        Assert.Equal(7, seven.Length);
        Assert.All(seven, volume => Assert.Single(volume.Items));
        Assert.Contains("maximum of 7", Assert.Throws<InvalidDataException>(() =>
            LibraryCapacity.Split(root, items, capacity)).Message);
    }

    [Fact]
    public void LibraryCapacity_ReservesEachLaterVolumesAdvertisedSize()
    {
        var root = new VirtualDirectory("", DateTimeOffset.UnixEpoch);
        var games = new VirtualDirectory("Games", DateTimeOffset.UnixEpoch);
        root.Add(games);
        var items = new List<LibraryItem>();
        for (var index = 0; index < 3; index++)
        {
            var name = $"game{index}";
            var game = new VirtualDirectory(name, DateTimeOffset.UnixEpoch);
            game.Add(new SparseVirtualFile("default.xex", (index == 0 ? 2L : 1L) * 1024 * 1024 * 1024));
            games.Add(game);
            items.Add(new LibraryItem(name, "iso", index, [$"Games/{name}"]));
        }
        var twoGames = new VirtualDirectory("", DateTimeOffset.UnixEpoch);
        var remainingGames = new VirtualDirectory("Games", DateTimeOffset.UnixEpoch);
        remainingGames.Add(games.Find("game1")!);
        remainingGames.Add(games.Find("game2")!);
        twoGames.Add(remainingGames);
        const long step = 64L * 1024 * 1024;
        var limit = new Fat32Disk(twoGames).Length + step;

        var exact = LibraryCapacity.Split(root, items, limit);
        Assert.Equal(2, exact.Length);
        Assert.Equal(new[] { "game1", "game2" }, exact[1].Items.Select(item => item.Source));

        var below = LibraryCapacity.Split(root, items, limit - Fat32Disk.SectorSize);
        Assert.Equal(3, below.Length);
        Assert.Equal(new[] { "game0", "game1", "game2" }, below.SelectMany(volume => volume.Items).Select(item => item.Source));
        Assert.All(below, volume => Assert.Single(volume.Items));
        for (var index = 0; index < below.Length; index++)
            Assert.True(new Fat32Disk(below[index].Root).Length <= limit - Fat32Disk.SectorSize - index * step);
    }

    [Fact]
    public void LibraryCapacity_RejectsItemTooLargeForItsAssignedVolume()
    {
        var root = new VirtualDirectory("", DateTimeOffset.UnixEpoch);
        var games = new VirtualDirectory("Games", DateTimeOffset.UnixEpoch);
        root.Add(games);
        var items = new List<LibraryItem>();
        foreach (var (name, size) in new[] { ("small", 128L * 1024 * 1024), ("large", 2L * 1024 * 1024 * 1024) })
        {
            var game = new VirtualDirectory(name, DateTimeOffset.UnixEpoch);
            game.Add(new SparseVirtualFile("default.xex", size));
            games.Add(game);
            items.Add(new LibraryItem(name == "small" ? "a" : "b", "iso", items.Count, [$"Games/{name}"]));
        }

        var error = Assert.Throws<InvalidDataException>(() =>
            LibraryCapacity.Split(root, items, 2L * 1024 * 1024 * 1024 + 20L * 1024 * 1024));
        Assert.Contains("volume 2", error.Message);
        Assert.Contains(": b", error.Message);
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

        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);

        Assert.Empty(library.Excluded);
        Assert.Equal(2, library.Games.Count);
        Assert.Contains(library.Games, game => game.LaunchPath.StartsWith("Games/ISOs/", StringComparison.Ordinal));
        Assert.Contains(library.Games, game => game.LaunchPath.StartsWith("Games/Original/", StringComparison.Ordinal));
        Assert.Single(library.GodPackages);
        Assert.Equal(2, library.ContentPackages.Count);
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

        using var library = await IsoLibrary.OpenAsync(null, null, null, false,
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
        using (var library = await IsoLibrary.OpenAsync(null, null, null, false,
                   Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root))
            before = library.Snapshot;
        File.SetLastWriteTimeUtc(path, FixedTime.AddMinutes(1));
        using var changed = await IsoLibrary.OpenAsync(null, null, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);
        Assert.NotEqual(before, changed.Snapshot);
    }

    [Fact]
    public async Task OpenAsync_ImportsNestedGodPackagesIntoNativeContentAndPreservesBytes()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "packages");
        var files = WriteExistingGod(root, "downloads/nested", "F80225C335658B915BCE", 0x44500802, 0x7000);
        using var library = await IsoLibrary.OpenAsync(null, null, null, false,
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
        Assert.Null(library.Root.Find("Games/ISOs"));
    }

    [Fact]
    public async Task OpenAsync_CombinesIsoAndGodAndRejectsIncompleteAndDuplicatePackages()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        WriteIso(isoRoot, "game.iso", 1, 2, 1, 1, 0x51);
        var godRoot = Path.Combine(temp.Path, "god");
        WriteExistingGod(godRoot, "a", "PACKAGE", 0x12345678, 0x7000);
        WriteExistingGod(godRoot, "b", "package", 0x12345678, 0x7000);
        var incomplete = WriteExistingGod(godRoot, "c", "broken", 0xabcdef01, 0x5000);
        File.Delete(incomplete.Part);
        using var library = await IsoLibrary.OpenAsync(null, isoRoot, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, isoMetadataLayout: false, godRoot: godRoot);

        Assert.Equal("Games/game/default.xex", Assert.Single(library.Games).LaunchPath);
        Assert.Equal("Content/0000000000000000/12345678/00007000/PACKAGE",
            Assert.Single(library.GodPackages).PackagePath);
        Assert.Equal(2, library.Excluded.Count);
        Assert.Contains(library.Excluded, item => item.Reason.Contains("Duplicate GOD", StringComparison.Ordinal));
        Assert.Contains(library.Excluded, item => item.Reason.Contains("header requires", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAsync_GodSnapshotChangesWhenPartChanges()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "god");
        var files = WriteExistingGod(root, "game", "package", 0x12345678, 0x5000);
        string before;
        using (var library = await IsoLibrary.OpenAsync(null, null, null, false,
                   Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root))
            before = library.Snapshot;
        File.SetLastWriteTimeUtc(files.Part, FixedTime.AddMinutes(1));
        using var changed = await IsoLibrary.OpenAsync(null, null, null, false,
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
        using var library = await IsoLibrary.OpenAsync(null, null, null, false,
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
        using var library = await IsoLibrary.OpenAsync(null, null, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);

        Assert.Single(library.GodPackages);
        Assert.Contains(library.Excluded, item => item.Reason.Contains("matching header", StringComparison.Ordinal));
        Assert.Contains(library.Excluded, item => item.Reason.Contains("consecutive", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAsync_GeneratedGodTakesPrecedenceOverImportedCollision()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        WriteIso(isoRoot, "game.iso", 1, 2, 1, 1, 0x51);
        var godRoot = Path.Combine(temp.Path, "god");
        WriteExistingGod(godRoot, "game", "00000002", 1, 0x7000);
        using var library = await IsoLibrary.OpenAsync(null, isoRoot, null, true,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: godRoot);

        Assert.Equal("Content/0000000000000000/00000001/00007000/00000002",
            Assert.Single(library.Games).GodPackage);
        Assert.Empty(library.GodPackages);
        Assert.Contains(library.Excluded, item => item.Reason.Contains("Duplicate GOD", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAsync_GodOnlyExportsXbox360PackageWithoutGamesTree()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        WriteIso(isoRoot, "game.iso", 0x12345678, 0x55667788, 1, 1, 0x51);

        using var library = await IsoLibrary.OpenAsync(null, isoRoot, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godOnly: true);

        var packagePath = "Content/0000000000000000/12345678/00007000/55667788";
        var header = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(packagePath));
        var data = Assert.IsAssignableFrom<VirtualFile>(
            library.Root.Find(packagePath + ".data/Data0000"));
        var headerBytes = new byte[0xB000];
        await header.ReadExactlyAsync(0, headerBytes);
        var game = Assert.Single(library.Games);

        Assert.Equal(packagePath, game.LaunchPath);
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

        using var library = await IsoLibrary.OpenAsync(isoPath, null, null, true, cache,
            NullLogger.Instance, isoMetadataLayout: false);

        var data = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(
            "Content/0000000000000000/12345678/00007000/55667788.data/Data0000"));
        var payload = new byte[1];
        await data.ReadExactlyAsync(0x4000, payload);
        Assert.Equal(0x51, payload[0]);
    }

    [Fact]
    public async Task OpenAsync_GodOnlyProjectsOriginalXboxWithNormalizedDiscMetadata()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        var xbe = CreateOriginalExecutable(0x56550022, "Original");
        WriteIso(isoRoot, "original.iso", 0, 0, 0, 0, 0x52,
            executableOverride: xbe, executableName: "default.xbe");

        using var library = await IsoLibrary.OpenAsync(null, isoRoot, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godOnly: true);

        var packagePath = "Content/0000000000000000/56550022/00005000/56550022";
        var header = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(packagePath));
        var data = Assert.IsAssignableFrom<VirtualFile>(
            library.Root.Find(packagePath + ".data/Data0000"));
        var headerBytes = new byte[0xB000];
        await header.ReadExactlyAsync(0, headerBytes);
        var game = Assert.Single(library.Games);

        Assert.Equal(packagePath, game.LaunchPath);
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
    public async Task OpenAsync_RejectsGodOnlySelectionAndFourKilobyteNonGodOnlyGeometry()
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "game.iso", 1, 2, 1, 1, 0x53);
        var cache = Path.Combine(temp.Path, "cache");

        await Assert.ThrowsAsync<ArgumentException>(() => IsoLibrary.OpenAsync(
            iso, null, null, false, cache, NullLogger.Instance, selectionOnly: true, godOnly: true));
        await Assert.ThrowsAsync<ArgumentException>(() => IsoLibrary.OpenAsync(
            iso, null, null, false, cache, NullLogger.Instance, sectorBytes: 4096));
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryImpliesGodOnlySelectionAndKeepsApiGeometryExplicit()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "automatic.iso", 0x11111111, 0x22222222, 1, 1, 0x53);

        using var defaultGeometry = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache-512"), NullLogger.Instance, autoLibrary: true);

        Assert.True(defaultGeometry.AutoLibrary);
        Assert.True(defaultGeometry.SelectionOnly);
        Assert.True(defaultGeometry.GodOnly);
        Assert.Equal(512, defaultGeometry.SectorBytes);
        Assert.Null(defaultGeometry.Root.Find("Games"));
        var automaticGame = Assert.Single(defaultGeometry.Catalog);
        var automaticPackage = Assert.Single(defaultGeometry.Games, game => game.Source == automaticGame.Source)
            .GodPackage!;
        Assert.Equal(new[] { automaticGame.Id }, defaultGeometry.ResolveSelection([]));
        Assert.IsAssignableFrom<VirtualFile>(defaultGeometry.ProjectSelection([]).Find(automaticPackage));
        Assert.Equal(512, new Fat32Disk(defaultGeometry.Root, sectorBytes: defaultGeometry.SectorBytes).SectorBytes);

        using var fourKGeometry = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache-4096"), NullLogger.Instance, sectorBytes: 4096, autoLibrary: true);

        Assert.True(fourKGeometry.AutoLibrary);
        Assert.True(fourKGeometry.GodOnly);
        Assert.Equal(4096, fourKGeometry.SectorBytes);
        Assert.Equal(4096, new Fat32Disk(fourKGeometry.Root, sectorBytes: fourKGeometry.SectorBytes).SectorBytes);
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryRetainsSamePathVariantsAndProjectsOnlyTheChosenSourcesBytes()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        const uint titleId = 0x11111111;
        const uint mediaId = 0xAAAA0001;
        WriteIso(root, "iso-copy.iso", titleId, mediaId, 1, 1, 0x81);
        WriteExistingGod(root, "imports", mediaId.ToString("x8"), titleId, 0x7000, mediaId: mediaId);
        WriteIso(root, "independent.iso", titleId, 0xAAAA0002, 1, 1, 0x82);

        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, isoMetadataLayout: false,
            godRoot: root, autoLibrary: true);

        Assert.Empty(library.Duplicates);
        Assert.Equal(3, library.Catalog.Count);
        Assert.Equal(3, library.Catalog.Select(game => game.ContentIdentity).Distinct().Count());
        var imported = Assert.Single(library.Catalog, game => game.Kind == "god");
        var generated = Assert.Single(library.Catalog, game => game.Source == "iso-copy.iso");
        var independent = Assert.Single(library.Catalog, game => game.Source == "independent.iso");
        Assert.Equal(imported.TitleId, generated.TitleId);
        Assert.Equal(imported.MediaId, generated.MediaId);
        var group = Assert.Single(library.GameGroups);
        Assert.Equal(3, group.Versions.Count);
        var importedVersion = Assert.Single(group.Versions,
            version => version.Discs.Any(disc => disc.Id == imported.Id));
        var generatedVersion = Assert.Single(group.Versions,
            version => version.Discs.Any(disc => disc.Id == generated.Id));
        var independentVersion = Assert.Single(group.Versions,
            version => version.Discs.Any(disc => disc.Id == independent.Id));
        Assert.False(library.IsAutomaticallyIncluded(importedVersion.Id));
        Assert.False(library.IsAutomaticallyIncluded(generatedVersion.Id));
        Assert.True(library.IsAutomaticallyIncluded(independentVersion.Id));
        var importedPackagePath = Assert.Single(library.GodPackages,
            package => package.Source == imported.Source).PackagePath;
        var generatedPackagePath = Assert.Single(library.Games,
            game => game.Source == generated.Source).GodPackage!;
        Assert.NotEqual(importedPackagePath, generatedPackagePath);
        Assert.Equal(importedPackagePath, generatedPackagePath, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(new[] { independent.Id }, library.ResolveSelection([]));
        Assert.Throws<ArgumentException>(() => library.ProjectSelection([imported.Id, generated.Id]));
        var automaticProjection = library.ProjectSelection([]);
        await AssertGodPayloadAsync(automaticProjection, 0xAAAA0002, 0x82);
        Assert.Null(automaticProjection.Find(generatedPackagePath + ".data/Data0000"));

        var importedProjection = library.ProjectSelection([imported.Id]);
        var importedData = Assert.IsAssignableFrom<VirtualFile>(
            importedProjection.Find(importedPackagePath + ".data/Data0000"));
        var importedBytes = new byte[4];
        await importedData.ReadExactlyAsync(0, importedBytes);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, importedBytes);
        await AssertGodPayloadAsync(importedProjection, 0xAAAA0002, 0x82);

        var generatedProjection = library.ProjectSelection([generated.Id]);
        var generatedData = Assert.IsAssignableFrom<VirtualFile>(
            generatedProjection.Find(generatedPackagePath + ".data/Data0000"));
        var payload = new byte[1];
        await generatedData.ReadExactlyAsync(0x4000, payload);
        Assert.Equal(new byte[] { 0x81 }, payload);
        await AssertGodPayloadAsync(generatedProjection, 0xAAAA0002, 0x82);
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryCanonicalizesOnlyMatchingIdentityToImportedGod()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        var godRoot = Path.Combine(temp.Path, "imports");
        WriteIso(isoRoot, "matching.iso", 0x12345678, 0x55667788, 1, 1, 0x91);
        string packagePath;
        using (var generated = await IsoLibrary.OpenAsync(null, isoRoot, null, false,
                   Path.Combine(temp.Path, "generate-cache"), NullLogger.Instance,
                   isoMetadataLayout: false, godOnly: true))
        {
            var game = Assert.Single(generated.Games);
            packagePath = game.GodPackage!["Content/".Length..];
            await CopyGodPackageAsync(generated.Root, game.GodPackage!, godRoot);
        }

        using var library = await IsoLibrary.OpenAsync(null, isoRoot, null, false,
            Path.Combine(temp.Path, "auto-cache"), NullLogger.Instance, isoMetadataLayout: false,
            godRoot: godRoot, autoLibrary: true);

        var duplicate = Assert.Single(library.Duplicates);
        var canonical = Assert.Single(library.Catalog);
        Assert.Equal("matching.iso", duplicate.Source);
        Assert.Equal("Content/" + packagePath + ".data", duplicate.CanonicalSource);
        Assert.Contains("identity", duplicate.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("god", canonical.Kind);
        Assert.Equal(duplicate.CanonicalSource, canonical.Source);
        Assert.Equal(new[] { canonical.Id }, library.ResolveSelection([]));
        var data = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(
            $"Content/{packagePath}.data/Data0000"));
        var payload = new byte[1];
        await data.ReadExactlyAsync(0x4000, payload);
        Assert.Equal(new byte[] { 0x91 }, payload);
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryKeepsGODVariantsWithDifferentDeclaredDescriptorMetadata()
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

        using var library = await IsoLibrary.OpenAsync(null, null, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root, autoLibrary: true);

        Assert.Equal(2, library.Catalog.Count);
        Assert.Empty(library.Duplicates);
        Assert.NotEqual(library.Catalog[0].ContentIdentity, library.Catalog[1].ContentIdentity);
        Assert.Equal(2, Assert.Single(library.GameGroups).Versions.Count);
        Assert.Empty(library.ResolveSelection([]));
        foreach (var game in library.Catalog)
        {
            var imported = Assert.Single(library.GodPackages, package => package.Source == game.Source);
            var header = Assert.IsAssignableFrom<VirtualFile>(
                library.ProjectSelection([game.Id]).Find(imported.PackagePath));
            var metadata = new byte[0x3ad];
            await header.ReadExactlyAsync(0, metadata);
            Assert.Equal(game.Source.StartsWith("second/", StringComparison.Ordinal) ? (byte)0x06 : (byte)0,
                metadata[0x37A]);
        }
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryGroupsOnlyCompleteUniqueNativeGodDiscSets()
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

        using var library = await IsoLibrary.OpenAsync(null, null, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root, autoLibrary: true);

        var group = Assert.Single(library.GameGroups);
        Assert.Equal(7, group.Versions.Count);
        var validSet = Assert.Single(group.Versions,
            version => version.Discs.Any(disc => disc.Source == "valid/10000001.data"));
        Assert.False(validSet.Ambiguous);
        Assert.Equal(2, validSet.Discs.Count);
        var ambiguousSets = group.Versions.Where(version =>
            version.Discs.Any(disc => disc.Version >= 10)).ToArray();
        Assert.Equal(6, ambiguousSets.Length);
        Assert.All(ambiguousSets, version =>
        {
            Assert.True(version.Ambiguous);
            Assert.Single(version.Discs);
        });
        var conflictingCopies = ambiguousSets.Where(version =>
            version.Discs[0].Source.StartsWith("duplicate-a/", StringComparison.Ordinal) ||
            version.Discs[0].Source.StartsWith("duplicate-b/", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, conflictingCopies.Length);
        Assert.All(conflictingCopies, version => Assert.False(library.IsAutomaticallyIncluded(version.Id)));
        var automaticallyIncluded = group.Versions.Except(conflictingCopies).ToArray();
        Assert.All(automaticallyIncluded, version => Assert.True(library.IsAutomaticallyIncluded(version.Id)));
        var expectedAutomaticIds = automaticallyIncluded.SelectMany(version => version.Discs)
            .Select(disc => disc.Id).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedAutomaticIds, library.ResolveSelection([]));

        var validDisc1 = Assert.Single(validSet.Discs, disc => disc.Source == "valid/10000001.data");
        var validDisc2 = Assert.Single(validSet.Discs, disc => disc.Source == "valid/10000002.data");
        var selection = library.ResolveSelection([validDisc1.Id]);
        Assert.Contains(validDisc1.Id, selection);
        Assert.Contains(validDisc2.Id, selection);
        Assert.Equal(expectedAutomaticIds, selection);
        Assert.Empty(conflictingCopies.SelectMany(version => version.Discs).Select(disc => disc.Id)
            .Intersect(selection));
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryExcludesZeroTitleIdWhileLegacyGodOnlyStillExportsIt()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "zero-title.iso", 0, 0x20000001, 1, 1, 0x20);
        WriteIso(root, "valid.iso", 0x12345678, 0x20000002, 1, 1, 0x21);

        using var automatic = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "auto-cache"), NullLogger.Instance, autoLibrary: true);

        Assert.DoesNotContain(automatic.Catalog, game => game.Source == "zero-title.iso");
        Assert.Contains(automatic.Excluded, item => item.Source == "zero-title.iso" &&
            item.Reason.Contains("nonzero title ID", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("valid.iso", Assert.Single(automatic.Catalog).Source);
        Assert.Equal(512, automatic.SectorBytes);

        using var legacy = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "legacy-cache"), NullLogger.Instance,
            isoMetadataLayout: false, godOnly: true);

        var zeroTitle = Assert.Single(legacy.Games, game => game.Source == "zero-title.iso");
        Assert.Equal("00000000", zeroTitle.TitleId);
        Assert.StartsWith("Content/0000000000000000/00000000/00007000/", zeroTitle.GodPackage);
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryExposesCanonicalInstallDiscGOD()
    {
        using var temp = new TemporaryDirectory();
        var isoRoot = Path.Combine(temp.Path, "isos");
        var godRoot = Path.Combine(temp.Path, "imports");
        WriteIsoWithContent(isoRoot, "Content Install Disc.iso", "one", 0x11111111, "Bonus");
        string packagePath;
        using (var generated = await IsoLibrary.OpenAsync(null, isoRoot, null, false,
                   Path.Combine(temp.Path, "generate-cache"), NullLogger.Instance,
                   isoMetadataLayout: false, godOnly: true))
        {
            packagePath = Assert.Single(generated.Games).GodPackage!;
            await CopyGodPackageAsync(generated.Root, packagePath, godRoot);
        }

        using var library = await IsoLibrary.OpenAsync(null, isoRoot, null, false,
            Path.Combine(temp.Path, "auto-cache"), NullLogger.Instance, isoMetadataLayout: false,
            godRoot: godRoot, autoLibrary: true);

        var canonical = Assert.Single(library.Catalog);
        Assert.Equal("god", canonical.Kind);
        Assert.False(canonical.ContentOnly);
        Assert.Single(library.Duplicates);
        Assert.Single(library.GameGroups);
        Assert.Contains(canonical.Id, library.ResolveSelection([]));
        Assert.NotNull(library.ProjectSelection([]).Find(packagePath));
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryLeavesVersionSetsUnselectedUntilOneIsChosen()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "automatic.iso", 0x22222222, 0x30000001, 1, 1, 0x71);
        uint[] mediaIds = [0x10000001, 0x10000002];
        WriteDiscSetIso(root, "a1.iso", 0x11111111, mediaIds[0], 1, 1, mediaIds, payload: 0xA1);
        WriteDiscSetIso(root, "a2.iso", 0x11111111, mediaIds[1], 2, 1, mediaIds, payload: 0xA2);
        WriteDiscSetIso(root, "b1.iso", 0x11111111, mediaIds[0], 1, 2, mediaIds, payload: 0xB1);
        WriteDiscSetIso(root, "b2.iso", 0x11111111, mediaIds[1], 2, 2, mediaIds, payload: 0xB2);

        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, autoLibrary: true, sectorBytes: 4096);

        var automatic = Assert.Single(library.Catalog, game => game.Source == "automatic.iso");
        var automaticPackage = Assert.Single(library.Games, game => game.Source == automatic.Source).GodPackage!;
        var group = Assert.Single(library.GameGroups, candidate => candidate.Key.EndsWith("11111111", StringComparison.Ordinal));
        Assert.Equal(2, group.Versions.Count);
        var versionA = Assert.Single(group.Versions, version => version.Discs.Any(disc => disc.Source == "a1.iso"));
        var versionB = Assert.Single(group.Versions, version => version.Discs.Any(disc => disc.Source == "b1.iso"));
        Assert.All(versionA.Discs, disc => Assert.Equal(1u, disc.Version));
        Assert.All(versionB.Discs, disc => Assert.Equal(2u, disc.Version));
        Assert.Equal(new[] { automatic.Id }, library.ResolveSelection([]));
        var automaticProjection = library.ProjectSelection([]);
        Assert.IsAssignableFrom<VirtualFile>(automaticProjection.Find(automaticPackage));
        Assert.Null(automaticProjection.Find("Content/0000000000000000/11111111/00007000/10000001"));

        var a1 = Assert.Single(versionA.Discs, disc => disc.Source == "a1.iso");
        var a2 = Assert.Single(versionA.Discs, disc => disc.Source == "a2.iso");
        var b1 = Assert.Single(versionB.Discs, disc => disc.Source == "b1.iso");
        var b2 = Assert.Single(versionB.Discs, disc => disc.Source == "b2.iso");
        Assert.Contains(a1.Id, library.ResolveSelection([a1.Id]));
        Assert.Contains(a2.Id, library.ResolveSelection([a1.Id]));
        Assert.DoesNotContain(b1.Id, library.ResolveSelection([a1.Id]));
        Assert.DoesNotContain(b2.Id, library.ResolveSelection([a1.Id]));

        var projectionA = library.ProjectSelection([a1.Id]);
        var projectionB = library.ProjectSelection([b1.Id]);
        await AssertGodPayloadAsync(projectionA, 0x10000001, 0xA1);
        await AssertGodPayloadAsync(projectionA, 0x10000002, 0xA2);
        await AssertGodPayloadAsync(projectionB, 0x10000001, 0xB1);
        await AssertGodPayloadAsync(projectionB, 0x10000002, 0xB2);
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryIncludesDistinctMediaVersionsAndProjectsEachPackage()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        const uint titleId = 0x11111111;
        WriteIso(root, "edition-a.iso", titleId, 0x10000001, 1, 1, 0xA1);
        WriteIso(root, "edition-b.iso", titleId, 0x10000002, 1, 1, 0xB2);

        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, isoMetadataLayout: false, autoLibrary: true);

        var group = Assert.Single(library.GameGroups);
        Assert.Equal(2, group.Versions.Count);
        var editionA = Assert.Single(group.Versions,
            version => version.Discs[0].Source == "edition-a.iso");
        var editionB = Assert.Single(group.Versions,
            version => version.Discs[0].Source == "edition-b.iso");
        Assert.NotEqual(editionA.Discs[0].MediaId, editionB.Discs[0].MediaId);
        Assert.All(group.Versions, version => Assert.True(library.IsAutomaticallyIncluded(version.Id)));
        Assert.Equal(new[] { editionA.Id, editionB.Id }.Order(StringComparer.Ordinal),
            library.ResolveSelection([]));

        var projection = library.ProjectSelection([]);
        await AssertGodPayloadAsync(projection, 0x10000001, 0xA1);
        await AssertGodPayloadAsync(projection, 0x10000002, 0xB2);
    }

    [Fact]
    public async Task ServerControl_AutoLibraryIncludesIncompleteAndAmbiguousVersionsWithWarnings()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteDiscSetIso(root, "incomplete.iso", 0x11111111, 0x10000001, 1, 1,
            [0x10000001, 0x10000002], payload: 0xA1);
        WriteDiscSetIso(root, "ambiguous.iso", 0x11111111, 0x20000001, 1, 2,
            [0x20000001, 0x20000002], discSetSize: 0, payload: 0xB2);

        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, isoMetadataLayout: false, autoLibrary: true);
        var versions = library.GameGroups.SelectMany(group => group.Versions).ToArray();
        var incomplete = Assert.Single(versions, version => version.Discs[0].Source == "incomplete.iso");
        var ambiguous = Assert.Single(versions, version => version.Discs[0].Source == "ambiguous.iso");
        Assert.Equal(1, incomplete.MissingDiscs);
        Assert.True(ambiguous.Ambiguous);
        Assert.All(versions, version => Assert.True(library.IsAutomaticallyIncluded(version.Id)));
        Assert.Equal(new[] { incomplete.Id, ambiguous.Id }.Order(StringComparer.Ordinal),
            library.ResolveSelection([]));
        var projection = library.ProjectSelection([]);
        await AssertGodPayloadAsync(projection, 0x10000001, 0xA1);
        await AssertGodPayloadAsync(projection, 0x20000001, 0xB2);

        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", Path.Combine(temp.Path, "selection.json"),
            new HttpClient(new ControlTestHandler()));
        var page = ControlRequest("GET", true);
        await control.Handle(page);
        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        Assert.Contains("incomplete.iso", html);
        Assert.Contains("Missing discs: 1", html);
        Assert.Contains("ambiguous.iso", html);
        Assert.Contains("Disc set could not be matched automatically; only the listed disc is included.", html);
    }

    [Fact]
    public async Task OpenAsync_AutoLibraryReusesHashCacheForUnchangedFingerprintAndRebuildsAfterChange()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var iso = WriteIso(root, "cached.iso", 0x12345678, 0x55667788, 1, 1, 0x61);
        var cache = Path.Combine(temp.Path, "cache");

        using (await IsoLibrary.OpenAsync(null, root, null, false, cache, NullLogger.Instance,
                   isoMetadataLayout: false, autoLibrary: true))
        {
        }
        var firstCache = Assert.Single(Directory.GetFiles(cache, "*.hashes"));

        using (await IsoLibrary.OpenAsync(null, root, null, false, cache, NullLogger.Instance,
                   isoMetadataLayout: false, autoLibrary: true))
        {
        }
        Assert.Equal(firstCache, Assert.Single(Directory.GetFiles(cache, "*.hashes")));

        File.SetLastWriteTimeUtc(iso, FixedTime.AddMinutes(1));
        using (await IsoLibrary.OpenAsync(null, root, null, false, cache, NullLogger.Instance,
                   isoMetadataLayout: false, autoLibrary: true))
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
        WriteIso(temp.Path, "360.iso", 1, 2, 1, 1, 0x31, displayTitle: "Xbox 360 Game");
        var xbe = CreateOriginalExecutable(0x56550022, "AvP: Extinction");
        WriteIso(temp.Path, "original.xiso.iso", 0, 0, 0, 0, 0x32,
            executableOverride: xbe, executableName: "default.xbe");

        using var library = await IsoLibrary.OpenAsync(null, temp.Path, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        Assert.Empty(library.Excluded);
        Assert.Equal(2, library.Games.Count);
        var original = Assert.Single(library.Games, game => game.Source == "original.xiso.iso");
        Assert.Equal("Games/Original/AvP_ Extinction [56550022]/default.xbe", original.LaunchPath);
        Assert.Equal("56550022", original.TitleId);
        var file = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(original.LaunchPath));
        var actual = new byte[xbe.Length];
        await file.ReadExactlyAsync(0, actual);
        Assert.Equal(xbe, actual);
        Assert.Contains(library.Games, game => game.LaunchPath == "Games/ISOs/Xbox 360 Game [00000001][00000002]/default.xex");
        Assert.Equal(new byte[] { 0x32 }, await ReadPayload(library, "Original/AvP_ Extinction [56550022]"));
    }

    [Fact]
    public async Task OpenAsync_OriginalCollisionsKeepBothIsoViewsAndOnlyFirstGodProjection()
    {
        using var temp = new TemporaryDirectory();
        var xbe = CreateOriginalExecutable(0x12345678, "Original");
        WriteIso(temp.Path, "a.iso", 0, 0, 0, 0, 0x41, executableOverride: xbe, executableName: "default.xbe");
        WriteIso(temp.Path, "b.iso", 0, 0, 0, 0, 0x42, executableOverride: xbe, executableName: "default.xbe");
        using var library = await OpenRoot(temp.Path, Path.Combine(temp.Path, "cache"), god: true);

        Assert.Empty(library.Excluded);
        Assert.Equal(2, library.Games.Count);
        Assert.Equal("Games/Original/Original [12345678] (1)/default.xbe", library.Games[0].LaunchPath);
        Assert.Equal("Games/Original/Original [12345678] (2)/default.xbe", library.Games[1].LaunchPath);
        const string expectedGodPath = "Content/0000000000000000/12345678/00005000/12345678";
        Assert.Equal(expectedGodPath, library.Games[0].GodPackage);
        Assert.Null(library.Games[1].GodPackage);
        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(expectedGodPath));
        Assert.Equal(new byte[] { 0x41 }, await ReadPayload(library, "Original/Original [12345678] (1)"));
        Assert.Equal(new byte[] { 0x42 }, await ReadPayload(library, "Original/Original [12345678] (2)"));
        Assert.Contains(library.Warnings, warning =>
            warning.Reason.Contains("Duplicate GOD package path", StringComparison.Ordinal));
        Assert.DoesNotContain(library.Warnings, warning =>
            warning.Reason.Contains("GOD projection is not supported", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAsync_GodOnlyOriginalCollisionExcludesDuplicateInsteadOfKeepingIsoOnlyGame()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var xbe = CreateOriginalExecutable(0x12345678, "Original");
        WriteIso(root, "a.iso", 0, 0, 0, 0, 0x41, executableOverride: xbe, executableName: "default.xbe");
        WriteIso(root, "b.iso", 0, 0, 0, 0, 0x42, executableOverride: xbe, executableName: "default.xbe");
        var logger = new RecordingLogger();

        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), logger, isoMetadataLayout: false, godOnly: true);

        var game = Assert.Single(library.Games);
        Assert.Equal("a.iso", game.Source);
        Assert.Equal("Content/0000000000000000/12345678/00005000/12345678", game.LaunchPath);
        Assert.Equal(game.LaunchPath, game.GodPackage);
        Assert.DoesNotContain(library.Games, candidate => candidate.GodPackage is null);
        Assert.Contains(library.Excluded, item => item.Source == "b.iso" &&
            item.Reason.Contains("Duplicate GOD package path", StringComparison.Ordinal));
        Assert.Contains(logger.Warnings, warning => warning.Contains("b.iso", StringComparison.Ordinal) &&
            warning.Contains("Duplicate GOD package path", StringComparison.Ordinal));
        Assert.Null(library.Root.Find("Games"));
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
        var xbe = CreateOriginalExecutable(0, "");
        var iso = WriteIso(temp.Path, "fallback.iso", 0, 0, 0, 0, 0x31,
            executableOverride: xbe, executableName: "default.xbe");

        using var library = await IsoLibrary.OpenAsync(iso, null, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, isoMetadataLayout: false);

        Assert.Equal("Games/Original/fallback/default.xbe", Assert.Single(library.Games).LaunchPath);
        Assert.Contains(library.Warnings, warning => warning.Reason.Contains("XBE certificate has no title", StringComparison.Ordinal));
        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(library.Games[0].LaunchPath));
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
            IsoLibrary.OpenAsync(iso, null, null, false, Path.Combine(temp.Path, "cache"), NullLogger.Instance));
        Assert.Contains("certificate is truncated", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsync_RecursiveLibraryPreservesPathsDiscsAndIndependentReadsWithoutGod()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "first/disc.iso", 0x11111111, 0xAAAA0001, 1, 2, 0x31);
        WriteIso(root, "first/disc2.ISO", 0x11111111, 0xAAAA0002, 2, 2, 0x32);
        WriteIso(root, "second/disc.iso", 0x22222222, 0xBBBB0001, 1, 1, 0x33);
        File.WriteAllText(Path.Combine(root, "not-an-iso.txt"), "not an ISO");
        var cache = Path.Combine(temp.Path, "unused-cache");

        using var library = await OpenRoot(root, cache);

        Assert.False(library.IsSingleIso);
        Assert.Empty(library.Excluded);
        Assert.Equal(3, library.Games.Count);
        var first = Assert.Single(library.Games, game => game.Source == "first/disc.iso");
        var secondDisc = Assert.Single(library.Games, game => game.Source == "first/disc2.ISO");
        var other = Assert.Single(library.Games, game => game.Source == "second/disc.iso");
        Assert.Equal("Games/first/disc/default.xex", first.LaunchPath);
        Assert.Equal("Games/first/disc2/default.xex", secondDisc.LaunchPath);
        Assert.Equal("Games/second/disc/default.xex", other.LaunchPath);
        Assert.Equal("11111111", first.TitleId);
        Assert.Equal("AAAA0001", first.MediaId);
        Assert.Equal((byte)1, first.DiscNumber);
        Assert.Equal((byte)2, first.DiscCount);
        Assert.Equal((byte)2, secondDisc.DiscNumber);
        Assert.Null(first.GodPackage);
        Assert.Null(library.Root.Find("Content"));
        Assert.False(Directory.Exists(cache));
        Assert.Equal(new byte[] { 0x31 }, await ReadPayload(library, "first/disc"));
        Assert.Equal(new byte[] { 0x32 }, await ReadPayload(library, "first/disc2"));
        Assert.Equal(new byte[] { 0x33 }, await ReadPayload(library, "second/disc"));
        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(first.LaunchPath));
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

        Assert.Equal("good.iso", Assert.Single(library.Games).Source);
        Assert.Equal(new byte[] { 0x45 }, await ReadPayload(library, "good"));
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
            IsoLibrary.OpenAsync(Path.Combine(invalid, "bad.iso"), null, null, false, cache, NullLogger.Instance,
                isoMetadataLayout: false));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            IsoLibrary.OpenAsync(null, null, null, false, cache, NullLogger.Instance, isoMetadataLayout: false));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            IsoLibrary.OpenAsync(good, Path.GetDirectoryName(good), null, false, cache, NullLogger.Instance,
                isoMetadataLayout: false));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            IsoLibrary.OpenAsync(null, Path.GetDirectoryName(good), "Ambiguous", false, cache, NullLogger.Instance,
                isoMetadataLayout: false));
    }

    [Fact]
    public async Task OpenAsync_DefaultMetadataLayoutUsesDisplayTitleAndPreservesIsoPayloadWithoutGodCache()
    {
        using var temp = new TemporaryDirectory();
        const uint titleId = 0x10203040;
        const uint mediaId = 0xA0B0C0D0;
        var isoPath = WriteIso(temp.Path, "original-name.iso", titleId, mediaId, 1, 2, 0x5A,
            displayTitle: "Actual display title");
        var cache = Path.Combine(temp.Path, "unused-cache");

        using var library = await IsoLibrary.OpenAsync(
            isoPath, null, null, false, cache, NullLogger.Instance);

        var game = Assert.Single(library.Games);
        Assert.Equal("Actual display title", game.Title);
        Assert.Equal("Games/ISOs/Actual display title [10203040][Disc 1 of 2][A0B0C0D0]/default.xex", game.LaunchPath);
        Assert.Equal((byte)2, game.DiscCount);
        Assert.Empty(library.Excluded);
        Assert.Empty(library.Warnings);
        Assert.Null(game.GodPackage);
        Assert.Null(library.Root.Find("Content"));
        Assert.False(Directory.Exists(cache));
        Assert.Equal(new byte[] { 0x5A }, await ReadPayloadAt(library, game.LaunchPath));
        Assert.Equal(new byte[] { 0x5A }, await ReadPayload(library, "ISOs/Actual display title [10203040][Disc 1 of 2][A0B0C0D0]"));
    }

    [Fact]
    public async Task OpenAsync_SingleIsoTitleOverrideUsesMetadataLayoutAndManualTitle()
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "disc.iso", 0x12345678, 0xABCDEF01, 1, 1, 0x5A,
            displayTitle: "Embedded title");

        using var library = await IsoLibrary.OpenAsync(
            iso, null, "Manual title", false, Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var game = Assert.Single(library.Games);
        Assert.True(library.IsSingleIso);
        Assert.Equal("Manual title", game.Title);
        Assert.Equal("Games/ISOs/Manual title [12345678][ABCDEF01]/default.xex", game.LaunchPath);
        Assert.Equal(new byte[] { 0x5A }, await ReadPayloadAt(library, game.LaunchPath));
        Assert.Empty(library.Warnings);
    }

    [Fact]
    public async Task OpenAsync_EncryptedLzxTitleDrivesLayoutWithoutChangingExecutableBytes()
    {
        using var temp = new TemporaryDirectory();
        const string title = "Synthetic café 世界";
        var executable = XexTitleFixtures.CreateProtectedExecutable(title, compression: 2);
        var iso = WriteIso(temp.Path, "unrelated-filename.iso", XexTitleFixtures.DefaultTitleId,
            XexTitleFixtures.DefaultMediaId, 2, 3, 0x83, executableOverride: executable);
        var cache = Path.Combine(temp.Path, "unused-cache");

        using var library = await IsoLibrary.OpenAsync(
            iso, null, null, false, cache, NullLogger.Instance);

        var game = Assert.Single(library.Games);
        Assert.Equal(title, game.Title);
        Assert.Equal("Games/ISOs/Synthetic café 世界 [A1B2C3D4][Disc 2 of 3][11223344]/default.xex",
            game.LaunchPath);
        Assert.Equal(new byte[] { 0x83 }, await ReadPayloadAt(library, game.LaunchPath));
        var file = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(game.LaunchPath));
        var exported = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(0, exported);
        Assert.Equal(executable, exported);
        Assert.Empty(library.Warnings);
        Assert.Empty(library.Excluded);
        Assert.False(Directory.Exists(cache));
    }

    [Fact]
    public async Task OpenAsync_MissingTitleMetadataFallsBackAndReportsLoggerAndLibraryWarning()
    {
        using var temp = new TemporaryDirectory();
        var isoPath = WriteIso(temp.Path, "filename fallback.iso", 1, 2, 1, 1, 0x5B);
        var logger = new RecordingLogger();

        using var library = await IsoLibrary.OpenAsync(
            isoPath, null, null, false, Path.Combine(temp.Path, "cache"), logger);

        var game = Assert.Single(library.Games);
        Assert.Equal("filename fallback", game.Title);
        Assert.Equal("Games/ISOs/filename fallback [00000001][00000002]/default.xex", game.LaunchPath);
        var warning = Assert.Single(library.Warnings);
        Assert.Equal("filename fallback.iso", warning.Source);
        Assert.Contains("filename", warning.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logger.Warnings, message => message.Contains("filename fallback.iso", StringComparison.Ordinal));
        Assert.Empty(library.Excluded);
    }

    [Fact]
    public async Task OpenAsync_SanitizesInvalidFatCharactersInDisplayTitle()
    {
        using var temp = new TemporaryDirectory();
        const string title = "A/B:C*D?E\"F<G>H|I\nZ";
        var iso = WriteIso(temp.Path, "sanitize.iso", 0x01020304, 0x05060708, 1, 1, 0x5C,
            displayTitle: title);

        using var library = await IsoLibrary.OpenAsync(
            iso, null, null, false, Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var game = Assert.Single(library.Games);
        Assert.Equal(title, game.Title);
        Assert.Equal("Games/ISOs/A_B_C_D_E_F_G_H_I_Z [01020304][05060708]/default.xex", game.LaunchPath);
        Assert.Contains(library.Warnings, warning => warning.Source == "sanitize.iso" &&
            warning.Reason.Contains("normalized", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OpenAsync_UsesUntitledWhenSanitizedDisplayTitleIsEmpty()
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "empty-title.iso", 0x01020304, 0x05060709, 1, 1, 0x5C,
            displayTitle: " . ");

        using var library = await IsoLibrary.OpenAsync(
            iso, null, null, false, Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        Assert.Equal(".", Assert.Single(library.Games).Title);
        Assert.Equal("Games/ISOs/Untitled [01020304][05060709]/default.xex",
            Assert.Single(library.Games).LaunchPath);
    }

    [Fact]
    public async Task OpenAsync_TruncatesDisplayTitleAtRuneBoundaryAndAllowsExactly160Utf16Units()
    {
        using var temp = new TemporaryDirectory();
        WriteIso(temp.Path, "one.iso", 1, 11, 1, 1, 0x5D,
            displayTitle: new string('A', 159) + "😀");
        WriteIso(temp.Path, "two.iso", 2, 12, 1, 1, 0x5E,
            displayTitle: new string('B', 158) + "😀");

        using var library = await IsoLibrary.OpenAsync(
            null, temp.Path, null, false, Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var first = Assert.Single(library.Games, game => game.Source == "one.iso");
        var second = Assert.Single(library.Games, game => game.Source == "two.iso");
        var firstComponent = first.LaunchPath["Games/ISOs/".Length..].Split(" [", 2)[0];
        var secondComponent = second.LaunchPath["Games/ISOs/".Length..].Split(" [", 2)[0];
        Assert.Equal(159, firstComponent.Length);
        Assert.Equal(new string('A', 159), firstComponent);
        Assert.Equal(160, secondComponent.Length);
        Assert.Equal(new string('B', 158) + "😀", secondComponent);
        Assert.False(char.IsHighSurrogate(firstComponent[^1]));
        Assert.True(char.IsHighSurrogate(secondComponent[^2]));
        Assert.True(char.IsLowSurrogate(secondComponent[^1]));
    }

    [Fact]
    public async Task OpenAsync_PreservesUnspecifiedDiscMetadataAndFullCatalogTitleWhenGeneratingGod()
    {
        using var temp = new TemporaryDirectory();
        string title = new string('T', 62) + "😀";
        WriteIso(temp.Path, "long-title.iso", 0x12345678, 0x55667788, 0, 0, 0x5F,
            displayTitle: title);

        using var library = await IsoLibrary.OpenAsync(null, temp.Path, null, true,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, isoMetadataLayout: true,
            selectionOnly: true);

        var game = Assert.Single(library.Catalog);
        Assert.Equal(title, game.Title);
        Assert.Equal((byte)0, game.DiscNumber);
        Assert.Equal((byte)0, game.DiscCount);
        Assert.Contains(library.Warnings, warning => warning.Source == "long-title.iso" &&
            warning.Reason == "Disc number and count are unspecified (0/0); preserving the original metadata in the GOD header.");
        Assert.Contains(library.Warnings, warning => warning.Source == "long-title.iso" &&
            warning.Reason == "GOD header display title truncated to fit its UTF-16 field; the catalog retains the full title.");
    }

    [Fact]
    public async Task OpenAsync_DiscAndMediaIdentitySeparateDefaultLayoutPaths()
    {
        using var temp = new TemporaryDirectory();
        WriteIso(temp.Path, "disc-one.iso", 7, 9, 1, 2, 0x61, displayTitle: "Multi Disc");
        WriteIso(temp.Path, "disc-two.iso", 7, 9, 2, 2, 0x62, displayTitle: "Multi Disc");
        WriteIso(temp.Path, "other-media.iso", 7, 10, 1, 1, 0x63, displayTitle: "Multi Disc");

        using var library = await IsoLibrary.OpenAsync(
            null, temp.Path, null, false, Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        Assert.Equal(3, library.Games.Count);
        Assert.Equal(3, library.Games.Select(game => game.LaunchPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(library.Games, game => game.LaunchPath.EndsWith("Multi Disc [00000007][Disc 1 of 2][00000009]/default.xex", StringComparison.Ordinal));
        Assert.Contains(library.Games, game => game.LaunchPath.EndsWith("Multi Disc [00000007][Disc 2 of 2][00000009]/default.xex", StringComparison.Ordinal));
        Assert.Contains(library.Games, game => game.LaunchPath.EndsWith("Multi Disc [00000007][0000000A]/default.xex", StringComparison.Ordinal));
        Assert.Equal(new byte[] { 0x61 }, await ReadPayloadAt(library, Assert.Single(library.Games, game => game.Source == "disc-one.iso").LaunchPath));
        Assert.Equal(new byte[] { 0x62 }, await ReadPayloadAt(library, Assert.Single(library.Games, game => game.Source == "disc-two.iso").LaunchPath));
        Assert.Equal(new byte[] { 0x63 }, await ReadPayloadAt(library, Assert.Single(library.Games, game => game.Source == "other-media.iso").LaunchPath));
    }

    [Theory]
    [InlineData(0u, 0u, (byte)1, (byte)1, "Optional")]
    [InlineData(1u, 0u, (byte)1, (byte)1, "Optional [00000001]")]
    [InlineData(0u, 2u, (byte)1, (byte)1, "Optional [00000002]")]
    [InlineData(0u, 0u, (byte)2, (byte)3, "Optional [Disc 2 of 3]")]
    [InlineData(1u, 2u, (byte)0, (byte)0, "Optional [00000001][00000002]")]
    [InlineData(1u, 2u, (byte)1, (byte)0, "Optional [00000001][00000002]")]
    [InlineData(1u, 2u, (byte)0, (byte)2, "Optional [00000001][00000002]")]
    public async Task OpenAsync_MetadataSuffixOmitsUnavailableGroupsAndEmptyBrackets(uint titleId, uint mediaId,
        byte discNumber, byte discCount, string folder)
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "unrelated.iso", titleId, mediaId, discNumber, discCount, 0x64,
            displayTitle: "Optional");

        using var library = await IsoLibrary.OpenAsync(
            iso, null, null, false, Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        var game = Assert.Single(library.Games);
        Assert.Equal($"Games/ISOs/{folder}/default.xex", game.LaunchPath);
        Assert.Equal(new byte[] { 0x64 }, await ReadPayloadAt(library, game.LaunchPath));
    }

    [Fact]
    public async Task OpenAsync_DuplicateAndSanitizedCaseCollisionFoldersKeepIndependentGamesWithStablePaths()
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
        var logger = new RecordingLogger();
        var cache = Path.Combine(temp.Path, "cache");

        Dictionary<string, string> paths;
        using (var library = await IsoLibrary.OpenAsync(null, root, null, false, cache, logger))
        {
            Assert.Equal(7, library.Games.Count);
            Assert.Empty(library.Excluded);
            Assert.Equal(4, library.Warnings.Count(warning => warning.Reason.Contains(
                "Duplicate ISO metadata folder", StringComparison.Ordinal)));
            Assert.Equal(4, logger.Warnings.Count(message =>
                message.Contains("Duplicate ISO metadata folder", StringComparison.Ordinal)));
            Assert.Equal(library.Games.Count, library.Games.Select(game => game.LaunchPath)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count());
            var firstExact = Assert.Single(library.Games, game => game.Source == "01-exact.iso");
            var secondExact = Assert.Single(library.Games, game => game.Source == "02-exact.iso");
            var thirdExact = Assert.Single(library.Games, game => game.Source == "07-exact.iso");
            Assert.Equal("Games/ISOs/Exact [00000001][0000000B] (1)/default.xex", firstExact.LaunchPath);
            Assert.Equal("Games/ISOs/Exact [00000001][0000000B] (2)/default.xex", secondExact.LaunchPath);
            Assert.Equal("Games/ISOs/Exact [00000001][0000000B] (3)/default.xex", thirdExact.LaunchPath);
            Assert.DoesNotContain('[', firstExact.LaunchPath["Games/ISOs/Exact [00000001][0000000B]".Length..]);
            Assert.DoesNotContain('[', secondExact.LaunchPath["Games/ISOs/Exact [00000001][0000000B]".Length..]);
            Assert.DoesNotContain('[', thirdExact.LaunchPath["Games/ISOs/Exact [00000001][0000000B]".Length..]);
            foreach (var game in library.Games)
                Assert.Equal(new byte[] { PayloadFor(game.Source) }, await ReadPayloadAt(library, game.LaunchPath));
            paths = library.Games.ToDictionary(game => game.Source, game => game.LaunchPath, StringComparer.Ordinal);
        }

        using var repeated = await IsoLibrary.OpenAsync(null, root, null, false, cache, NullLogger.Instance);
        Assert.Equal(paths, repeated.Games.ToDictionary(game => game.Source, game => game.LaunchPath, StringComparer.Ordinal));
    }

    [Fact]
    public async Task OpenAsync_MetadataOptionChangesSnapshotAndLayoutIsStable()
    {
        using var temp = new TemporaryDirectory();
        var legacyRelativePath = "ISOs/Snapshot Title [11112222][33334444]";
        var root = Path.Combine(temp.Path, "library-root");
        WriteIso(root, legacyRelativePath + ".iso", 0x11112222, 0x33334444, 1, 1, 0x77,
            displayTitle: "Snapshot Title");
        var cache = Path.Combine(temp.Path, "cache");

        string metadataSnapshot;
        string metadataPath;
        using (var metadata = await IsoLibrary.OpenAsync(null, root, null, false, cache, NullLogger.Instance))
        {
            metadataSnapshot = metadata.Snapshot;
            metadataPath = Assert.Single(metadata.Games).LaunchPath;
        }
        string legacySnapshot;
        using (var legacy = await IsoLibrary.OpenAsync(null, root, null, false, cache, NullLogger.Instance,
                   isoMetadataLayout: false))
        {
            legacySnapshot = legacy.Snapshot;
            Assert.Equal(metadataPath, Assert.Single(legacy.Games).LaunchPath);
        }
        using var repeated = await IsoLibrary.OpenAsync(null, root, null, false, cache, NullLogger.Instance);

        Assert.NotEqual(metadataSnapshot, legacySnapshot);
        Assert.Equal(metadataPath, Assert.Single(repeated.Games).LaunchPath);
        Assert.Equal(metadataSnapshot, repeated.Snapshot);
    }

    [Fact]
    public async Task OpenAsync_DuplicateGodPackageKeepsBothIsoViewsAndCleansDuplicateCache()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "a.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x81, displayTitle: "Same GOD identity");
        WriteIso(root, "b.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x82, displayTitle: "Same GOD identity");
        var cache = Path.Combine(temp.Path, "cache");
        var logger = new RecordingLogger();

        using (var library = await IsoLibrary.OpenAsync(null, root, null, true, cache, logger))
        {
            Assert.Equal(2, library.Games.Count);
            Assert.Empty(library.Excluded);
            Assert.Single(library.Games, game => game.GodPackage is not null);
            Assert.Single(library.Games, game => game.GodPackage is null);
            Assert.Single(Directory.GetFiles(cache, "*.hashes"));
            Assert.Single(library.Warnings, warning => warning.Reason.Contains(
                "Duplicate GOD package path", StringComparison.Ordinal));
            Assert.Contains(logger.Warnings, message => message.Contains(
                "Duplicate GOD package path", StringComparison.Ordinal));
            Assert.Equal(new byte[] { 0x81 }, await ReadPayloadAt(library,
                Assert.Single(library.Games, game => game.Source == "a.iso").LaunchPath));
            Assert.Equal(new byte[] { 0x82 }, await ReadPayloadAt(library,
                Assert.Single(library.Games, game => game.Source == "b.iso").LaunchPath));
        }

        Assert.Empty(Directory.GetFiles(cache, "*.hashes"));
    }

    [Fact]
    public async Task OpenAsync_SingleIsoHonorsDefaultAndOverrideTitlesAndDirectoryCardinality()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var iso = WriteIso(root, "original.iso", 1, 2, 1, 1, 0x56);
        var cache = Path.Combine(temp.Path, "cache");
        using (var library = await IsoLibrary.OpenAsync(iso, null, null, false, cache, NullLogger.Instance,
                   isoMetadataLayout: false))
        {
            Assert.True(library.IsSingleIso);
            Assert.Equal("Games/original/default.xex", Assert.Single(library.Games).LaunchPath);
            Assert.Equal(new byte[] { 0x56 }, await ReadPayload(library, "original"));
        }
        using (var library = await IsoLibrary.OpenAsync(root, null, "Custom", false, cache, NullLogger.Instance,
                   isoMetadataLayout: false))
        {
            Assert.True(library.IsSingleIso);
            Assert.Equal("Games/Custom/default.xex", Assert.Single(library.Games).LaunchPath);
            Assert.Equal(new byte[] { 0x56 }, await ReadPayload(library, "Custom"));
        }
        var empty = Path.Combine(temp.Path, "empty");
        Directory.CreateDirectory(empty);
        WriteIso(empty, "nested/only.iso", 3, 4, 1, 1, 0x57);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            IsoLibrary.OpenAsync(empty, null, null, false, cache, NullLogger.Instance, isoMetadataLayout: false));
        WriteIso(root, "another.iso", 3, 4, 1, 1, 0x57);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            IsoLibrary.OpenAsync(root, null, null, false, cache, NullLogger.Instance, isoMetadataLayout: false));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            IsoLibrary.OpenAsync(iso, null, "bad/title", false, cache, NullLogger.Instance, isoMetadataLayout: false));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            IsoLibrary.OpenAsync(iso, null, @"bad\title", false, cache, NullLogger.Instance, isoMetadataLayout: false));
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
    public async Task OpenAsync_SnapshotChangesWithTitleAndGodOption()
    {
        using var temp = new TemporaryDirectory();
        var iso = WriteIso(temp.Path, "game.iso", 1, 2, 1, 1, 0x71);
        var cache = Path.Combine(temp.Path, "cache");
        string baseline;
        using (var library = await IsoLibrary.OpenAsync(iso, null, "One", false, cache, NullLogger.Instance,
                   isoMetadataLayout: false))
            baseline = library.Snapshot;
        using (var renamed = await IsoLibrary.OpenAsync(iso, null, "Two", false, cache, NullLogger.Instance,
                   isoMetadataLayout: false))
            Assert.NotEqual(baseline, renamed.Snapshot);
        using var withGod = await IsoLibrary.OpenAsync(iso, null, "One", true, cache, NullLogger.Instance,
            isoMetadataLayout: false);
        Assert.NotEqual(baseline, withGod.Snapshot);
    }

    [Fact]
    public async Task OpenAsync_MergesGodPackagesAndReleasesCachesAndSourcesOnDispose()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "one.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x81);
        WriteIso(root, "two.iso", 0x22222222, 0xBBBB0002, 1, 1, 0x82);
        var cache = Path.Combine(temp.Path, "cache");
        var library = await OpenRoot(root, cache, god: true);
        try
        {
            Assert.Empty(library.Excluded);
            Assert.Equal(2, library.Games.Count);
            foreach (var path in new[] {
                "Content/0000000000000000/11111111/00007000/AAAA0001",
                "Content/0000000000000000/22222222/00007000/BBBB0002" })
            {
                Assert.Contains(library.Games, game => game.GodPackage == path);
                var header = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(path));
                var magic = new byte[4];
                await header.ReadExactlyAsync(0, magic);
                Assert.Equal("LIVE", Encoding.ASCII.GetString(magic));
            }
            Assert.Equal(2, Directory.GetFiles(cache, "*.hashes").Length);
            var file = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find("Games/one/payload.bin"));
            var payload = new byte[1];
            await file.ReadExactlyAsync(0, payload);
            Assert.Equal(new byte[] { 0x81 }, payload);
            library.Dispose();
            Assert.Empty(Directory.GetFiles(cache, "*.hashes"));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await file.ReadExactlyAsync(0, payload));
        }
        finally
        {
            library.Dispose();
        }
    }

    [Fact]
    public async Task OpenAsync_ExcludesDuplicateGodPackagePathInsteadOfOverwriting()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "a.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x91);
        WriteIso(root, "b.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x92);
        var logger = new RecordingLogger();
        using var library = await OpenRoot(root, Path.Combine(temp.Path, "cache"), god: true, logger: logger);

        var excluded = Assert.Single(library.Excluded);
        Assert.Contains(excluded.Source, new[] { "a.iso", "b.iso" });
        Assert.False(string.IsNullOrWhiteSpace(excluded.Reason));
        Assert.Contains(logger.Warnings, warning => warning.Contains(excluded.Source, StringComparison.OrdinalIgnoreCase));
        var path = "Content/0000000000000000/11111111/00007000/AAAA0001";
        Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(path));
        Assert.Single(library.Games, game => game.GodPackage == path);
    }

    [Fact]
    public async Task OpenAsync_SelectionCatalogIsAvailableOnlyInSelectionOnlyMode()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteSelectableLibraryFixtures(root);

        using var regular = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "regular-cache"));
        Assert.False(regular.SelectionOnly);
        Assert.Empty(regular.Catalog);
        Assert.Throws<InvalidOperationException>(() => regular.ProjectSelection(Array.Empty<string>()));

        using var selectable = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "selection-cache"),
            selectionOnly: true);
        Assert.True(selectable.SelectionOnly);
        Assert.Equal(3, selectable.Catalog.Count);
    }

    [Fact]
    public async Task OpenAsync_SelectionCatalogUsesStableIdsForIsoGodAndArcadeContent()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteSelectableLibraryFixtures(root);

        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"),
            selectionOnly: true);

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
    public async Task ServerControl_RendersMetadataAndSwitchableViewsWithoutChangingSelection()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteSelectableLibraryFixtures(root);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);
        var state = Path.Combine(temp.Path, "selection.json");
        var selected = library.Catalog[0];
        await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new[] { selected.Id }));
        var handler = new ControlTestHandler();
        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", state, new HttpClient(handler));
        var page = ControlRequest("GET", true);

        await control.Handle(page);

        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        Assert.Contains("value=\"cards\"", html);
        Assert.Contains("value=\"list\"", html);
        Assert.Contains("Search games", html);
        Assert.Contains("<button type=\"submit\" name=\"action\" value=\"apply\">Apply selection</button>", html);
        Assert.DoesNotContain(">Mount selection</button>", html);
        Assert.DoesNotContain(">Unmount</button>", html);
        Assert.Contains($"value=\"{selected.Id}\" selected", html);
        Assert.Contains("Xbox 360", html);
        Assert.Empty(handler.Mounts);
        Assert.Equal(new[] { selected.Id }, JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(state)));
    }

    [Fact]
    public async Task ServerControl_MarksSavedDiscGroupForMountedFilter()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteDiscSetIso(root, "first.iso", 0x11111111, 0x10000001, 1, 1, [0x10000001, 0x10000002]);
        WriteDiscSetIso(root, "second.iso", 0x11111111, 0x10000002, 2, 1, [0x10000001, 0x10000002]);
        WriteIso(root, "other.iso", 0x22222222, 1, 1, 1, 0x31);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);
        var second = Assert.Single(library.Catalog, game => game.Source == "second.iso");
        var state = Path.Combine(temp.Path, "selection.json");
        await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new[] { second.Id }));
        var handler = new ControlTestHandler();
        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", state, new HttpClient(handler));
        var page = ControlRequest("GET", true);

        await control.Handle(page);

        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        Assert.Contains("<legend>Show games (last saved selection)</legend>", html);
        Assert.Contains("name=\"mount-filter\" value=\"all\" checked", html);
        Assert.Contains("name=\"mount-filter\" value=\"mounted\"", html);
        Assert.Contains("name=\"mount-filter\" value=\"unmounted\"", html);
        Assert.Matches("<article class=\"game\" data-mounted=\"true\">.*?first\\.iso.*?second\\.iso.*?</article>", html);
        Assert.Matches("<article class=\"game\" data-mounted=\"false\">.*?other\\.iso.*?</article>", html);
        Assert.Empty(handler.Mounts);
        Assert.Equal(new[] { second.Id }, JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(state)));
    }

    [Fact]
    public async Task ServerControl_ServesOnlyAuthenticatedEmbeddedPackageIcons()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteSelectableLibraryFixtures(root);
        string package = Path.Combine(root, "arcade", "arcadefile");
        byte[] bytes = await File.ReadAllBytesAsync(package);
        byte[] png = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2];
        Encoding.BigEndianUnicode.GetBytes("<Game>").CopyTo(bytes, 0x411);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x1712), (uint)png.Length);
        png.CopyTo(bytes, 0x171a);
        await File.WriteAllBytesAsync(package, bytes);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);
        var arcade = Assert.Single(library.Catalog, game => game.Kind == "content");
        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", Path.Combine(temp.Path, "state.json"),
            new HttpClient(new ControlTestHandler()));
        var unauthorized = ControlRequest("GET", false);
        await control.Icon(unauthorized, arcade.Id);
        Assert.Equal(401, unauthorized.Response.StatusCode);

        var response = ControlRequest("GET", true);
        await control.Icon(response, arcade.Id);
        Assert.Equal("image/png", response.Response.ContentType);
        Assert.Equal(png, ((MemoryStream)response.Response.Body).ToArray());
        var missing = ControlRequest("GET", true);
        await control.Icon(missing, "not-a-game");
        Assert.Equal(404, missing.Response.StatusCode);

        var page = ControlRequest("GET", true);
        await control.Handle(page);
        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        Assert.Contains("&lt;Game&gt;", html);
        Assert.Contains($"/control/icon/{arcade.Id}", html);
        Assert.DoesNotContain("<Game>", html);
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

        using var library = await OpenSelectableLibrary(temp.Path, Path.Combine(temp.Path, "cache"), selectionOnly: true);

        var game = Assert.Single(library.Catalog);
        Assert.Equal("Original Xbox", game.Platform);
        Assert.Equal("NTSC-U, PAL", game.Region);
        Assert.Equal("T", game.Rating);
        Assert.True(game.SourceBytes > 0);
    }

    [Fact]
    public async Task ProjectSelection_AutoIncludesMatchingTitleContentWithoutMutatingLibraryOrOtherProjections()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteSelectableLibraryFixtures(root);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"),
            selectionOnly: true);
        var iso = Assert.Single(library.Catalog, game => game.Kind == "iso");
        var arcade = Assert.Single(library.Catalog, game => game.Kind == "content");
        const string matchingAddon = "Content/0000000000000000/11111111/00000002/matching-addon";
        const string unmatchedAddon = "Content/0000000000000000/33333333/00000002/unmatched-addon";
        const string arcadePath = "Content/0000000000000000/11111111/000D0000/arcadefile";

        Assert.Empty(Assert.IsType<VirtualDirectory>(library.Root.Find("Games")).Children);
        Assert.Null(library.Root.Find("Content"));
        var isoProjection = library.ProjectSelection([iso.Id]);
        Assert.IsAssignableFrom<VirtualFile>(isoProjection.Find("Games/xbox/default.xex"));
        Assert.IsAssignableFrom<VirtualFile>(isoProjection.Find(matchingAddon));
        Assert.Null(isoProjection.Find(unmatchedAddon));
        Assert.Null(isoProjection.Find(arcadePath));

        var arcadeProjection = library.ProjectSelection([arcade.Id]);
        Assert.IsAssignableFrom<VirtualFile>(arcadeProjection.Find(arcadePath));
        Assert.Null(arcadeProjection.Find("Games/xbox/default.xex"));
        Assert.IsAssignableFrom<VirtualFile>(isoProjection.Find("Games/xbox/default.xex"));
        Assert.Empty(Assert.IsType<VirtualDirectory>(library.Root.Find("Games")).Children);
        Assert.Null(library.Root.Find("Content"));

        var emptyProjection = library.ProjectSelection(Array.Empty<string>());
        Assert.Empty(Assert.IsType<VirtualDirectory>(emptyProjection.Find("Games")).Children);
        Assert.Null(emptyProjection.Find("Content"));
    }

    [Fact]
    public async Task ProjectSelection_ExposesIsoContentByPackageTitleWithoutSelectingInstaller()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteIso(root, "game.iso", 0x11111111, 1, 1, 1, 0x31);
        WriteIsoWithContent(root, "installer.iso", "ABCD1234", 0x11111111, "<Bonus>");
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);
        var game = Assert.Single(library.Catalog, item => item.Source == "game.iso");
        var available = Assert.Single(game.AvailableContent);
        Assert.Equal("<Bonus>", available.Name);
        Assert.StartsWith("installer.iso!/Content/", available.Source);
        Assert.Equal("Content/0000000000000000/11111111/00000002/ABCD1234", available.PackagePath);
        var projection = library.ProjectSelection([game.Id]);
        var package = Assert.IsAssignableFrom<VirtualFile>(projection.Find(available.PackagePath));
        var signature = new byte[4];
        await package.ReadExactlyAsync(0, signature);
        Assert.Equal("PIRS", Encoding.ASCII.GetString(signature));
        Assert.Null(projection.Find("Games/installer"));
        Assert.Null(library.ProjectSelection([]).Find("Content"));
        var installer = Assert.Single(library.Catalog, item => item.Source == "installer.iso");
        Assert.Empty(installer.AvailableContent);
        Assert.Null(library.ProjectSelection([installer.Id]).Find(available.PackagePath));

        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", Path.Combine(temp.Path, "state.json"),
            new HttpClient(new ControlTestHandler()));
        var page = ControlRequest("GET", true);
        await control.Handle(page);
        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        Assert.Contains("<summary>Available content (1)</summary>", html);
        Assert.Contains("&lt;Bonus&gt;", html);
        Assert.DoesNotContain("<Bonus>", html);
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
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);
        var game = Assert.Single(library.Catalog, item => item.Source == "game.iso");
        Assert.Equal("loose/duplicate", Assert.Single(game.AvailableContent).Source);
        Assert.Contains(library.Warnings, warning => warning.Source.StartsWith("duplicate.iso!/", StringComparison.Ordinal)
            && warning.Reason.Contains("Duplicate content package path", StringComparison.Ordinal));
        Assert.Contains(library.Warnings, warning => warning.Source.StartsWith("invalid.iso!/", StringComparison.Ordinal)
            && warning.Reason.Contains("invalid or unsupported", StringComparison.Ordinal));
        var projected = Assert.IsAssignableFrom<VirtualFile>(library.ProjectSelection([game.Id])
            .Find("Content/0000000000000000/11111111/00000002/duplicate"));
        var signature = new byte[4];
        await projected.ReadExactlyAsync(0, signature);
        Assert.Equal("LIVE", Encoding.ASCII.GetString(signature));

        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", Path.Combine(temp.Path, "state.json"),
            new HttpClient(new ControlTestHandler()));
        var page = ControlRequest("GET", true);
        await control.Handle(page);
        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        Assert.Contains("<summary>ISO content warnings (2)</summary>", html);
    }

    [Fact]
    public async Task ProjectSelection_RejectsDuplicateAndUnknownIdentifiers()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteSelectableLibraryFixtures(root);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"),
            selectionOnly: true);
        var validId = Assert.Single(library.Catalog, game => game.Kind == "iso").Id;

        Assert.Throws<ArgumentException>(() => library.ProjectSelection([validId, validId]));
        Assert.Throws<ArgumentException>(() => library.ProjectSelection(["ffffffffffffffffffffffff"]));
    }

    [Fact]
    public async Task ProjectSelection_GroupsMatchingDiscSetsAndRejectsDifferentVersions()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteDiscSetIso(root, "a1.iso", 0x11111111, 0x10000001, 1, 1, [0x10000001, 0x10000002]);
        WriteDiscSetIso(root, "a2.iso", 0x11111111, 0x10000002, 2, 1, [0x10000001, 0x10000002]);
        WriteDiscSetIso(root, "b1.iso", 0x11111111, 0x20000001, 1, 2, [0x20000001, 0x20000002]);
        WriteDiscSetIso(root, "b2.iso", 0x11111111, 0x20000002, 2, 2, [0x20000001, 0x20000002]);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);
        var group = Assert.Single(library.GameGroups);
        Assert.Equal(2, group.Versions.Count);
        var first = Assert.Single(group.Versions, version => version.Discs.Any(disc => disc.Source == "a1.iso"));
        var second = Assert.Single(group.Versions, version => version.Discs.Any(disc => disc.Source == "b1.iso"));
        Assert.Equal(2, first.Discs.Count);
        Assert.Equal(2, second.Discs.Count);
        var projection = library.ProjectSelection([first.Id]);
        Assert.NotNull(projection.Find("Games/a1/default.xex"));
        Assert.NotNull(projection.Find("Games/a2/default.xex"));
        Assert.Null(projection.Find("Games/b1/default.xex"));
        Assert.Throws<ArgumentException>(() => library.ProjectSelection([first.Id, second.Id]));
        var secondDisc = Assert.Single(first.Discs, disc => disc.Source == "a2.iso");
        Assert.NotNull(library.ProjectSelection([secondDisc.Id]).Find("Games/a1/default.xex"));

        var state = Path.Combine(temp.Path, "selection.json");
        await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new[] { first.Id, secondDisc.Id }));
        var handler = new ControlTestHandler();
        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", state, new HttpClient(handler));
        var page = ControlRequest("GET", true);
        await control.Handle(page);
        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        Assert.Contains("<select", html);
        Assert.Contains($"value=\"{first.Id}\" selected", html);
        Assert.Contains("a1.iso +", html);
        Assert.Contains("a2.iso", html);
        Assert.Contains("b1.iso", html);
        var csrf = Regex.Match(html, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new[] { first.Id, second.Id }));
        var savedConflict = ControlRequest("GET", true);
        await control.Handle(savedConflict);
        Assert.Contains("saved selection contains multiple versions",
            Encoding.UTF8.GetString(((MemoryStream)savedConflict.Response.Body).ToArray()));
        var conflict = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf, ["confirm"] = "yes", ["action"] = "mount",
            ["game"] = new StringValues([first.Id, second.Id])
        });
        await control.Handle(conflict);
        Assert.Equal(400, conflict.Response.StatusCode);
        Assert.Empty(handler.Mounts);
        var mount = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf, ["confirm"] = "yes", ["action"] = "mount",
            ["game"] = new StringValues(["", first.Id])
        });
        await control.Handle(mount);
        Assert.Equal(200, mount.Response.StatusCode);
        Assert.Single(handler.Mounts);
        Assert.Equal(new[] { first.Id }, JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(state)));
    }

    [Fact]
    public async Task GameGroups_KeepAmbiguousDiscCopiesSeparate()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteDiscSetIso(root, "a1.iso", 0x11111111, 0x10000001, 1, 1, [0x10000001, 0x10000002]);
        WriteDiscSetIso(root, "copy1.iso", 0x11111111, 0x10000001, 1, 1, [0x10000001, 0x10000002]);
        WriteDiscSetIso(root, "a2.iso", 0x11111111, 0x10000002, 2, 1, [0x10000001, 0x10000002]);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);
        var group = Assert.Single(library.GameGroups);
        Assert.Equal(3, group.Versions.Count);
        Assert.All(group.Versions, version => { Assert.True(version.Ambiguous); Assert.Single(version.Discs); });
        var a1 = Assert.Single(group.Versions, version => version.Discs[0].Source == "a1.iso");
        Assert.Null(library.ProjectSelection([a1.Id]).Find("Games/a2/default.xex"));
    }

    [Fact]
    public async Task GameGroups_ReportMissingDiscsAndKeepSharedInstallersSeparate()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteDiscSetIso(root, "incomplete.iso", 0x11111111, 0x10000001, 1, 1, [0x10000001, 0x10000002]);
        WriteIso(root, "installer-a.iso", 0xffed2000, 1, 1, 1, 0x31);
        WriteIso(root, "installer-b.iso", 0xffed2000, 2, 1, 1, 0x31);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);

        Assert.Equal(3, library.GameGroups.Count);
        var version = Assert.Single(Assert.Single(library.GameGroups,
            group => group.Versions[0].Discs[0].Source == "incomplete.iso").Versions);
        Assert.Equal(1, version.MissingDiscs);
        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", Path.Combine(temp.Path, "selection.json"),
            new HttpClient(new ControlTestHandler()));
        var page = ControlRequest("GET", true);
        await control.Handle(page);
        Assert.Contains("Missing discs: 1", Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray()));
    }

    [Theory]
    [InlineData(0U, 128U)]
    [InlineData(21U, 128U)]
    [InlineData(4096U, 128U)]
    [InlineData(36U, 1024U)]
    public async Task GameGroups_MalformedDiscSetRemainsSelectableWithWarning(uint size, uint offset)
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteDiscSetIso(root, "bad.iso", 0x11111111, 0x10000001, 1, 1,
            [0x10000001, 0x10000002], size, offset);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);
        var version = Assert.Single(Assert.Single(library.GameGroups).Versions);
        Assert.True(version.Ambiguous);
        Assert.Single(version.Discs);
        Assert.Contains(library.Warnings, warning => warning.Reason.Contains("disc-set metadata", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(library.ProjectSelection([version.Id]).Find("Games/bad/default.xex"));
    }

    [Fact]
    public async Task GameGroups_HideVerifiedInstallDiscButKeepAmbiguousSources()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteIso(root, "game.iso", 0x11111111, 1, 1, 1, 0x31);
        WriteIsoWithContent(root, "Content Install Disc.iso", "one", 0x11111111, "Bonus");
        WriteIsoWithContent(root, "unknown.iso", "two", 0x11111111, "Other");
        WriteIsoWithContent(root, "Broken Install Disc.iso", "three", 0x11111111, "Third", addInvalidContent: true);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);
        Assert.True(Assert.Single(library.Catalog, game => game.Source == "Content Install Disc.iso").ContentOnly);
        Assert.False(Assert.Single(library.Catalog, game => game.Source == "unknown.iso").ContentOnly);
        Assert.False(Assert.Single(library.Catalog, game => game.Source == "Broken Install Disc.iso").ContentOnly);
        Assert.DoesNotContain(library.GameGroups.SelectMany(group => group.Versions).SelectMany(version => version.Discs),
            game => game.Source == "Content Install Disc.iso");
        var main = Assert.Single(library.Catalog, game => game.Source == "game.iso");
        var projection = library.ProjectSelection([main.Id]);
        Assert.NotNull(projection.Find("Content/0000000000000000/11111111/00000002/one"));
        Assert.Null(projection.Find("Games/Content Install Disc"));
    }

    [Fact]
    public async Task AutoLibrary_NamesAndExposesInstallerAlongsideImportedContent()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        const string source = "Dark Souls II (World) (En,Fr) (Disc 2).iso";
        WriteIso(root, "game.iso", 0x11111111, 0x22222222, 1, 1, 0x31);
        WriteIsoWithContent(root, source, "one", 0x11111111, "Bonus");
        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, autoLibrary: true);

        var installer = Assert.Single(library.Catalog, game => game.Source == source);
        Assert.Equal("Dark Souls II (Disc 2) [Installer]", installer.Title);
        Assert.False(installer.ContentOnly);
        Assert.Contains(installer.Id, library.ResolveSelection([]));
        var projection = library.ProjectSelection([]);
        Assert.NotNull(projection.Find("Content/0000000000000000/11111111/00000002/one"));
        var game = Assert.Single(library.Games, item => item.Source == source);
        var header = Assert.IsAssignableFrom<VirtualFile>(projection.Find(game.GodPackage!));
        var display = new byte[128];
        await header.ReadExactlyAsync(0x411, display);
        Assert.Equal("Dark Souls II (Disc 2) [Installer]", Encoding.BigEndianUnicode.GetString(display).TrimEnd('\0'));
    }

    [Fact]
    public async Task AutoLibrary_ExposesGameAndNamedInstallDiscWithDistinctPackagePaths()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        const string installerSource = "Example (Europe) (Install Disc).iso";
        WriteIso(root, "game.iso", 0x11111111, 0x22222222, 1, 1, 0x31);
        WriteIsoWithContent(root, installerSource, "one", 0x11111111, "Bonus");
        string path = Path.Combine(root, installerSource);
        var image = File.ReadAllBytes(path);
        BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(3 * 2048 + 40), 0x33333333);
        BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(3 * 2048 + 52), 0x11111111);
        File.WriteAllBytes(path, image);
        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, autoLibrary: true);

        var game = Assert.Single(library.Catalog, item => item.Source == "game.iso");
        var installer = Assert.Single(library.Catalog, item => item.Source == installerSource);
        Assert.Equal("Example [Installer]", installer.Title);
        Assert.Contains(game.Id, library.ResolveSelection([]));
        Assert.Contains(installer.Id, library.ResolveSelection([]));
        var projection = library.ProjectSelection([]);
        Assert.NotNull(projection.Find(Assert.Single(library.Games, item => item.Source == "game.iso").GodPackage!));
        Assert.NotNull(projection.Find(Assert.Single(library.Games, item => item.Source == installerSource).GodPackage!));
    }

    [Theory]
    [InlineData("Fallout 3 - Game Add-On Pack - Broken Steel and Point Lookout (USA, Europe).iso",
        "Fallout 3 - Broken Steel and Point Lookout [Installer]")]
    [InlineData("Borderlands Triple Pack (USA, Europe) (En,Fr) (Borderlands - The Pre-Sequel! - Add-On Installation Disc).iso",
        "Borderlands Triple Pack - The Pre-Sequel! [Installer]")]
    [InlineData("Forza Motorsport 3 - Ultimate Collection (Europe, Australia) (Disc 2) (Content Install Disc).iso",
        "Forza Motorsport 3 - Ultimate Collection (Disc 2) [Installer]")]
    public async Task AutoLibrary_PreservesIdentifyingInstallerNames(string source, string expected)
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteIsoWithContent(root, source, "one", 0x11111111, "Bonus");
        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, autoLibrary: true);

        var installer = Assert.Single(library.Catalog);
        Assert.Equal(expected, installer.Title);
        var header = Assert.IsAssignableFrom<VirtualFile>(library.ProjectSelection([]).Find(
            Assert.Single(library.Games).GodPackage!));
        var display = new byte[128];
        await header.ReadExactlyAsync(0x411, display);
        Assert.Equal(expected, Encoding.BigEndianUnicode.GetString(display).TrimEnd('\0'));
    }

    [Theory]
    [InlineData("title_update.bin", true)]
    [InlineData("TITLE_UPDATE1.BIN", false)]
    [InlineData("ExpansionInstaller.ini", false)]
    public async Task GameGroups_KeepInstallerVisibleWhenRootUpdateOrConfigurationIsUnprocessed(
        string rootName, bool validUpdate)
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteIso(root, "game.iso", 0x11111111, 0x22222222, 1, 1, 0x31);
        WriteIsoWithContent(root, "Content Install Disc.iso", "one", 0x11111111, "Bonus");
        AddInstallerRootFile(Path.Combine(root, "Content Install Disc.iso"), rootName, validUpdate);
        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, autoLibrary: true);

        var installer = Assert.Single(library.Catalog, game => game.Source == "Content Install Disc.iso");
        Assert.False(installer.ContentOnly);
        Assert.Contains(library.GameGroups.SelectMany(group => group.Versions).SelectMany(version => version.Discs),
            game => game.Id == installer.Id);
        var warning = Assert.Single(library.Warnings, item =>
            item.Source == $"Content Install Disc.iso!/{rootName}");
        if (validUpdate)
            Assert.Contains("title 11111111, media 22222222, base version 00000002", warning.Reason);
        else if (rootName.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            Assert.Contains("configuration is not processed", warning.Reason);
        else
            Assert.Contains("invalid signature or content type", warning.Reason);
        Assert.DoesNotContain(library.ContentPackages, package => package.Source.EndsWith(rootName, StringComparison.Ordinal));
        Assert.NotNull(library.ProjectSelection([]).Find("Content/0000000000000000/11111111/00000002/one"));
    }

    [Fact]
    public async Task ServerControl_RequiresAuthenticationAndIdleConfirmationBeforeMount()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteSelectableLibraryFixtures(root);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);
        var handler = new ControlTestHandler();
        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", Path.Combine(temp.Path, "selection.json"),
            new HttpClient(handler));
        var unauthorized = ControlRequest("GET", false);
        await control.Handle(unauthorized);
        Assert.Equal(401, unauthorized.Response.StatusCode);
        Assert.Empty(handler.Mounts);

        var page = ControlRequest("GET", true);
        await control.Handle(page);
        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        var csrf = Regex.Match(html, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(csrf);
        var request = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf, ["action"] = "apply",
            ["game"] = library.Catalog[0].Id
        });
        await control.Handle(request);
        Assert.Equal(400, request.Response.StatusCode);
        Assert.Empty(handler.Mounts);
    }

    [Fact]
    public async Task ServerControl_AutoLibraryShowsActiveVersionsAndApplyingEmptySelectionKeepsLibraryMounted()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "automatic.iso", 0x22222222, 0x30000001, 1, 1, 0x71);
        uint[] mediaIds = [0x10000001];
        WriteDiscSetIso(root, "release-a.iso", 0x11111111, mediaIds[0], 1, 1, mediaIds, payload: 0xA1);
        WriteDiscSetIso(root, "release-b.iso", 0x11111111, mediaIds[0], 1, 2, mediaIds, payload: 0xB1);
        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, autoLibrary: true);
        var automatic = Assert.Single(library.Catalog, game => game.Source == "automatic.iso");
        var releaseA = Assert.Single(library.Catalog, game => game.Source == "release-a.iso");
        var releaseB = Assert.Single(library.Catalog, game => game.Source == "release-b.iso");
        var state = Path.Combine(temp.Path, "selection.json");
        var handler = new ControlTestHandler();
        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", state, new HttpClient(handler));
        var page = ControlRequest("GET", true);
        await control.Handle(page);
        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        var csrf = Regex.Match(html, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;

        Assert.NotEmpty(csrf);
        Assert.Contains("<title>Active versions | X360 NetDrive</title>", html);
        Assert.Contains("Versions with distinct package paths are included automatically", html);
        Assert.Contains("Automatically included", html);
        Assert.DoesNotContain($"name=\"game\" value=\"{automatic.Id}\"", html);
        Assert.DoesNotContain("<select", html);
        Assert.Contains($"name=\"game\" value=\"{releaseA.Id}\"", html);
        Assert.Contains($"name=\"game\" value=\"{releaseB.Id}\"", html);
        Assert.Contains("name=\"mount-filter\" value=\"mounted\"", html);
        Assert.Contains("value=\"mounted\"> Active</label>", html);
        Assert.Contains("name=\"mount-filter\" value=\"unmounted\"", html);
        Assert.Contains("value=\"unmounted\"> With conflicts</label>", html);
        Assert.DoesNotContain("Needs a choice", html);
        Assert.Contains(">Apply active versions</button>", html);
        Assert.Contains("name=\"confirm\" value=\"yes\" required", html);
        Assert.Empty(handler.Mounts);

        var unconfirmed = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf, ["action"] = "apply", ["game"] = releaseA.Id
        });
        await control.Handle(unconfirmed);
        Assert.Equal(400, unconfirmed.Response.StatusCode);
        Assert.Empty(handler.Mounts);

        var applyVersion = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf, ["confirm"] = "yes", ["action"] = "apply", ["game"] = releaseA.Id
        });
        await control.Handle(applyVersion);
        Assert.Equal(200, applyVersion.Response.StatusCode);
        Assert.Equal("/agent/mount", handler.LastPath);
        using (var payload = JsonDocument.Parse(Assert.Single(handler.Mounts)))
            Assert.Equal(releaseA.Id, Assert.Single(payload.RootElement.GetProperty("games")
                .EnumerateArray()).GetString());
        Assert.Equal(new[] { releaseA.Id }, JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(state)));

        var applyAutomaticDefaults = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf, ["confirm"] = "yes", ["action"] = "apply", ["game"] = ""
        });
        await control.Handle(applyAutomaticDefaults);
        Assert.Equal(200, applyAutomaticDefaults.Response.StatusCode);
        Assert.Equal("/agent/mount", handler.LastPath);
        using (var payload = JsonDocument.Parse(handler.Mounts[1]))
            Assert.Empty(payload.RootElement.GetProperty("games").EnumerateArray());
        Assert.Empty(JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(state))!);
        Assert.Contains("Active versions applied. Non-conflicting versions are included automatically",
            Encoding.UTF8.GetString(((MemoryStream)applyAutomaticDefaults.Response.Body).ToArray()));
    }

    [Fact]
    public async Task ServerControl_AutoLibraryListsScanWarningsAndExcludedSources()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "first.iso", 0x12345678, 0x55667788, 1, 1, 0x31, displayTitle: "Same title");
        WriteIso(root, "second.iso", 0x12345678, 0x55667788, 1, 1, 0x31, displayTitle: "Same title");
        WriteIso(root, "invalid.iso", 0x87654321, 0x88776655, 1, 1, 0x32, missingXex: true);
        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, autoLibrary: true);
        var handler = new ControlTestHandler();
        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", Path.Combine(temp.Path, "selection.json"),
            new HttpClient(handler));
        var page = ControlRequest("GET", true);

        await control.Handle(page);

        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        Assert.Contains(library.Warnings, warning => warning.Source == "second.iso" &&
            warning.Reason.Contains("Duplicate ISO metadata folder", StringComparison.Ordinal));
        Assert.Contains(library.Excluded, item => item.Source == "invalid.iso");
        Assert.Contains($"<summary>Library warnings ({library.Warnings.Count})</summary>", html);
        Assert.Contains("second.iso: Duplicate ISO metadata folder", html);
        Assert.Contains($"<summary>Excluded sources ({library.Excluded.Count})</summary>", html);
        Assert.Contains("invalid.iso:", html);
        Assert.DoesNotContain("ISO content warnings", html);
    }

    [Fact]
    public async Task ServerControl_AutoLibraryUsesVersionCheckboxesAndPreservesExplicitSelections()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "conflict-a.iso", 0x11111111, 0x10000001, 1, 1, 0xA1);
        WriteIso(root, "conflict-b.iso", 0x11111111, 0x10000001, 1, 1, 0xB1);
        WriteIso(root, "automatic.iso", 0x11111111, 0x10000002, 1, 1, 0xC1);
        WriteIso(root, "other-a.iso", 0x22222222, 0x20000001, 1, 1, 0xA2);
        WriteIso(root, "other-b.iso", 0x22222222, 0x20000001, 1, 1, 0xB2);
        WriteIso(root, "always.iso", 0x33333333, 0x30000001, 1, 1, 0xC3);
        using var library = await IsoLibrary.OpenAsync(null, root, null, false,
            Path.Combine(temp.Path, "cache"), NullLogger.Instance, isoMetadataLayout: false, autoLibrary: true);

        var firstGroup = Assert.Single(library.GameGroups,
            group => group.Key.EndsWith("11111111", StringComparison.Ordinal));
        var secondGroup = Assert.Single(library.GameGroups,
            group => group.Key.EndsWith("22222222", StringComparison.Ordinal));
        var firstChoice = Assert.Single(firstGroup.Versions,
            version => version.Discs[0].Source == "conflict-a.iso");
        var firstAlternative = Assert.Single(firstGroup.Versions,
            version => version.Discs[0].Source == "conflict-b.iso");
        var automatic = Assert.Single(firstGroup.Versions,
            version => version.Discs[0].Source == "automatic.iso");
        var secondChoice = Assert.Single(secondGroup.Versions,
            version => version.Discs[0].Source == "other-a.iso");
        var secondAlternative = Assert.Single(secondGroup.Versions,
            version => version.Discs[0].Source == "other-b.iso");
        Assert.False(library.IsAutomaticallyIncluded(firstChoice.Id));
        Assert.False(library.IsAutomaticallyIncluded(firstAlternative.Id));
        Assert.True(library.IsAutomaticallyIncluded(automatic.Id));
        Assert.False(library.IsAutomaticallyIncluded(secondChoice.Id));
        Assert.False(library.IsAutomaticallyIncluded(secondAlternative.Id));

        var handler = new ControlTestHandler();
        var state = Path.Combine(temp.Path, "selection.json");
        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", state, new HttpClient(handler));
        var page = ControlRequest("GET", true);
        await control.Handle(page);
        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        var csrf = Regex.Match(html, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;

        Assert.NotEmpty(csrf);
        Assert.DoesNotContain("<select", html);
        Assert.Contains(
            $"<input type=\"checkbox\" id=\"game-{firstChoice.Id}\" name=\"game\" value=\"{firstChoice.Id}\"", html);
        Assert.Contains(
            $"<input type=\"checkbox\" id=\"game-{firstAlternative.Id}\" name=\"game\" value=\"{firstAlternative.Id}\"", html);
        Assert.Contains(
            $"<input type=\"checkbox\" id=\"game-{secondChoice.Id}\" name=\"game\" value=\"{secondChoice.Id}\"", html);
        Assert.Contains(
            $"<input type=\"checkbox\" id=\"game-{secondAlternative.Id}\" name=\"game\" value=\"{secondAlternative.Id}\"", html);
        Assert.Contains($"name=\"game\" value=\"{firstChoice.Id}\"", html);
        Assert.Contains($"name=\"game\" value=\"{firstAlternative.Id}\"", html);
        Assert.Contains($"name=\"game\" value=\"{secondChoice.Id}\"", html);
        Assert.Contains($"name=\"game\" value=\"{secondAlternative.Id}\"", html);
        Assert.Contains("Automatically included", html);
        Assert.Contains("conflict-a.iso", html);
        Assert.Contains("conflict-b.iso", html);
        Assert.Contains("automatic.iso", html);
        Assert.Contains("data-auto=\"true\"", html);
        Assert.Contains("game.dataset.conflict === 'true'", html);
        Assert.DoesNotContain("Needs a choice", html);
        var cards = Regex.Matches(html, "<article class=\"game\".*?</article>", RegexOptions.Singleline)
            .Cast<Match>().Select(match => match.Value).ToArray();
        var mixedCard = Assert.Single(cards, card => card.Contains("automatic.iso", StringComparison.Ordinal));
        Assert.Contains("conflict-a.iso", mixedCard);
        Assert.Contains("conflict-b.iso", mixedCard);
        Assert.Contains("Automatically included", mixedCard);
        Assert.Contains("data-conflict=\"true\"", mixedCard);
        var automaticCard = Assert.Single(cards, card => card.Contains("always.iso", StringComparison.Ordinal));
        Assert.Contains("data-conflict=\"false\"", automaticCard);

        var rejected = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf,
            ["confirm"] = "yes",
            ["action"] = "apply",
            ["game"] = new StringValues([firstChoice.Id, firstAlternative.Id])
        });
        await control.Handle(rejected);
        Assert.Equal(400, rejected.Response.StatusCode);
        Assert.Empty(handler.Mounts);
        Assert.False(File.Exists(state));

        var apply = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf,
            ["confirm"] = "yes",
            ["action"] = "apply",
            ["game"] = new StringValues([firstChoice.Id, secondChoice.Id])
        });
        await control.Handle(apply);
        Assert.Equal(200, apply.Response.StatusCode);
        Assert.Single(handler.Mounts);
        Assert.Equal(new[] { firstChoice.Id, secondChoice.Id },
            JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(state)));
        using (var payload = JsonDocument.Parse(Assert.Single(handler.Mounts)))
            Assert.Equal(new[] { firstChoice.Id, secondChoice.Id },
                payload.RootElement.GetProperty("games").EnumerateArray()
                    .Select(id => id.GetString()).ToArray());

        var reloaded = ControlRequest("GET", true);
        await control.Handle(reloaded);
        var reloadedHtml = Encoding.UTF8.GetString(((MemoryStream)reloaded.Response.Body).ToArray());
        Assert.Contains($"value=\"{firstChoice.Id}\" checked", reloadedHtml);
        Assert.Contains($"value=\"{secondChoice.Id}\" checked", reloadedHtml);
        Assert.DoesNotContain($"value=\"{firstAlternative.Id}\" checked", reloadedHtml);
        Assert.DoesNotContain($"value=\"{secondAlternative.Id}\" checked", reloadedHtml);
        Assert.Contains("Automatically included", reloadedHtml);
    }

    [Fact]
    public async Task ServerControl_AppliesAndPersistsOnlyAcceptedSelections()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteSelectableLibraryFixtures(root);
        using var library = await OpenSelectableLibrary(root, Path.Combine(temp.Path, "cache"), selectionOnly: true);
        var handler = new ControlTestHandler();
        var state = Path.Combine(temp.Path, "selection.json");
        var control = new ServerControl(library, "http://pi.test:8080", "http://server.test:8081",
            "test-only-admin-token-0123456789abcdef", state, new HttpClient(handler));
        var page = ControlRequest("GET", true);
        await control.Handle(page);
        var html = Encoding.UTF8.GetString(((MemoryStream)page.Response.Body).ToArray());
        var csrf = Regex.Match(html, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        var selected = library.Catalog[0].Id;
        var request = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf, ["confirm"] = "yes", ["action"] = "apply", ["game"] = selected
        });
        await control.Handle(request);
        Assert.Equal(200, request.Response.StatusCode);
        Assert.Equal("/agent/mount", handler.LastPath);
        using var payload = JsonDocument.Parse(Assert.Single(handler.Mounts));
        Assert.Equal("http://server.test:8081/", payload.RootElement.GetProperty("serverUrl").GetString());
        Assert.True(payload.RootElement.GetProperty("confirm").GetBoolean());
        Assert.Equal(selected, Assert.Single(payload.RootElement.GetProperty("games").EnumerateArray()).GetString());
        Assert.Equal(new[] { selected }, JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(state)));

        handler.Reject = true;
        var failed = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf, ["confirm"] = "yes", ["action"] = "apply", ["game"] = library.Catalog[1].Id
        });
        await control.Handle(failed);
        Assert.Equal(502, failed.Response.StatusCode);
        Assert.Equal(new[] { selected }, JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(state)));

        handler.Reject = false;
        var unmount = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf, ["confirm"] = "yes", ["action"] = "unmount"
        });
        await control.Handle(unmount);
        Assert.Equal(200, unmount.Response.StatusCode);
        Assert.Equal("/agent/unmount", handler.LastPath);
        Assert.Equal(new[] { selected }, JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(state)));

        handler.Reject = true;
        var failedEmpty = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf, ["confirm"] = "yes", ["action"] = "apply", ["game"] = ""
        });
        await control.Handle(failedEmpty);
        Assert.Equal(502, failedEmpty.Response.StatusCode);
        Assert.Equal("/agent/unmount", handler.LastPath);
        Assert.Equal(new[] { selected }, JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(state)));

        handler.Reject = false;
        var empty = ControlRequest("POST", true, new Dictionary<string, StringValues>
        {
            ["csrf"] = csrf, ["confirm"] = "yes", ["action"] = "apply", ["game"] = ""
        });
        await control.Handle(empty);
        Assert.Equal(200, empty.Response.StatusCode);
        Assert.Equal("/agent/unmount", handler.LastPath);
        Assert.Empty(JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(state))!);
        Assert.Contains("No games selected; USB disconnected.",
            Encoding.UTF8.GetString(((MemoryStream)empty.Response.Body).ToArray()));
    }

    private static DefaultHttpContext ControlRequest(string method, bool authorized,
        Dictionary<string, StringValues>? form = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("server.test:8081");
        context.Response.Body = new MemoryStream();
        if (authorized)
            context.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(
                Encoding.UTF8.GetBytes("admin:test-only-admin-token-0123456789abcdef"));
        if (form is not null)
        {
            context.Request.ContentType = "application/x-www-form-urlencoded";
            context.Request.Form = new FormCollection(form);
        }
        return context;
    }

    private sealed class ControlTestHandler : HttpMessageHandler
    {
        public readonly List<string> Mounts = [];
        public bool Reject;
        public string? LastPath;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(new AuthenticationHeaderValue("Bearer", "test-only-admin-token-0123456789abcdef"),
                request.Headers.Authorization);
            if (request.Method == HttpMethod.Post)
            {
                LastPath = request.RequestUri!.AbsolutePath;
                Mounts.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(Reject ? HttpStatusCode.BadRequest : HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private static readonly DateTime FixedTime = new(2022, 1, 2, 3, 4, 6, DateTimeKind.Utc);

    private static void WriteSelectableLibraryFixtures(string root)
    {
        WriteIso(root, "xbox.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x31);
        WriteExistingGod(root, "imports", "legacy", 0x22222222, 0x7000);
        WriteContentPackage(root, "arcade", "arcadefile", 0x11111111, 0x000D0000);
        WriteContentPackage(root, "addons", "matching-addon", 0x11111111, 0x00000002);
        WriteContentPackage(root, "addons", "unmatched-addon", 0x33333333, 0x00000002);
    }

    private static Task<IsoLibrary> OpenSelectableLibrary(string root, string cache, bool selectionOnly = false,
        bool autoLibrary = false, int sectorBytes = Fat32Disk.SectorSize) =>
        IsoLibrary.OpenAsync(null, root, null, false, cache, NullLogger.Instance,
            isoMetadataLayout: false, godRoot: root, selectionOnly: selectionOnly,
            sectorBytes: sectorBytes, autoLibrary: autoLibrary);

    private static async Task CopyGodPackageAsync(VirtualDirectory sourceRoot, string contentPath, string destinationRoot)
    {
        var sourceHeader = Assert.IsAssignableFrom<VirtualFile>(sourceRoot.Find(contentPath));
        var sourceParts = Assert.IsType<VirtualDirectory>(sourceRoot.Find(contentPath + ".data"));
        string destinationHeader = Path.Combine(destinationRoot,
            contentPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(destinationHeader)!);
        await File.WriteAllBytesAsync(destinationHeader, await ReadAllAsync(sourceHeader));
        string destinationParts = destinationHeader + ".data";
        Directory.CreateDirectory(destinationParts);
        foreach (var part in sourceParts.Children)
        {
            var file = Assert.IsAssignableFrom<VirtualFile>(part);
            await File.WriteAllBytesAsync(Path.Combine(destinationParts, file.Name), await ReadAllAsync(file));
        }
    }

    private static async Task<byte[]> ReadAllAsync(VirtualFile file)
    {
        var bytes = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(0, bytes);
        return bytes;
    }

    private static async Task AssertGodPayloadAsync(VirtualDirectory root, uint mediaId, byte expected)
    {
        var data = Assert.IsAssignableFrom<VirtualFile>(root.Find(
            $"Content/0000000000000000/11111111/00007000/{mediaId:X8}.data/Data0000"));
        var actual = new byte[1];
        await data.ReadExactlyAsync(0x4000, actual);
        Assert.Equal(expected, actual[0]);
    }

    private static string WriteContentPackage(string root, string relative, string name, uint titleId, uint type)
    {
        string directory = Path.Combine(root, relative);
        Directory.CreateDirectory(directory);
        byte[] contents = new byte[0xb000];
        "LIVE"u8.CopyTo(contents);
        BinaryPrimitives.WriteUInt32BigEndian(contents.AsSpan(0x340), 0xad0e);
        BinaryPrimitives.WriteUInt32BigEndian(contents.AsSpan(0x344), type);
        BinaryPrimitives.WriteUInt32BigEndian(contents.AsSpan(0x360), titleId);
        contents[0x379] = 0x24;
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, contents);
        File.SetLastWriteTimeUtc(path, FixedTime);
        return path;
    }

    private static (string Header, string Part) WriteExistingGod(
        string root, string relative, string packageName, uint titleId, uint contentType,
        uint mediaId = 0, uint version = 0, byte discNumber = 0, byte discCount = 0)
    {
        var parent = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        var dataDir = Path.Combine(parent, packageName + ".data");
        Directory.CreateDirectory(dataDir);
        var header = new byte[0xb000];
        "LIVE"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x340), 0xad0e);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x344), contentType);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x354), mediaId);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x358), version);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x360), titleId);
        header[0x366] = discNumber;
        header[0x367] = discCount;
        header[0x379] = 0x24;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x39d), 1);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(0x3a1), 4);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x3a9), 1);
        var headerPath = Path.Combine(parent, packageName);
        var partPath = Path.Combine(dataDir, "Data0000");
        File.WriteAllBytes(headerPath, header);
        File.WriteAllBytes(partPath, [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(headerPath, FixedTime);
        File.SetLastWriteTimeUtc(partPath, FixedTime);
        return (headerPath, partPath);
    }

    private static Task<IsoLibrary> OpenRoot(string root, string cache, bool god = false, ILogger? logger = null) =>
        IsoLibrary.OpenAsync(null, root, null, god, cache, logger ?? NullLogger.Instance,
            isoMetadataLayout: false);

    private static async Task<byte[]> ReadPayload(IsoLibrary library, string gamePath)
    {
        var file = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find($"Games/{gamePath}/payload.bin"));
        var bytes = new byte[1];
        await file.ReadExactlyAsync(0, bytes);
        return bytes;
    }

    private static async Task<byte[]> ReadPayloadAt(IsoLibrary library, string launchPath)
    {
        var payloadPath = launchPath[..^"default.xex".Length] + "payload.bin";
        var file = Assert.IsAssignableFrom<VirtualFile>(library.Root.Find(payloadPath));
        var bytes = new byte[1];
        await file.ReadExactlyAsync(0, bytes);
        return bytes;
    }

    private static byte PayloadFor(string source) => source switch
    {
        "01-exact.iso" => 0x71,
        "02-exact.iso" => 0x72,
        "03-slash.iso" => 0x73,
        "04-question.iso" => 0x74,
        "05-lower.iso" => 0x75,
        "06-upper.iso" => 0x76,
        "07-exact.iso" => 0x77,
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Unknown fixture source.")
    };

    private static string WriteIso(string root, string relative, uint title, uint media,
        byte disc, byte discCount, byte payload, bool missingXex = false, string? displayTitle = null,
        byte[]? executableOverride = null, string executableName = "default.xex")
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var image = new byte[0x12000];
        var descriptor = image.AsSpan(0x10000, 2048);
        "MICROSOFT*XBOX*MEDIA"u8.CopyTo(descriptor);
        "MICROSOFT*XBOX*MEDIA"u8.CopyTo(descriptor[0x7EC..]);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[20..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[24..], 128);
        var table = image.AsSpan(2048, 128);
        var executable = executableOverride ?? (displayTitle is null
            ? CreateLegacyExecutable(title, media, disc, discCount)
            : XexTitleFixtures.CreateExecutable(title, XexTitleFixtures.CreateXdbf((1, displayTitle)),
                mediaId: media, discNumber: disc, discCount: discCount));
        WriteEntry(table, missingXex ? "readme.txt" : executableName, 3,
            checked((uint)executable.Length), 16);
        WriteEntry(table[64..], "payload.bin", 4, 1, 0);
        executable.CopyTo(image, 3 * 2048);
        image[4 * 2048] = payload;
        File.WriteAllBytes(path, image);
        File.SetLastWriteTimeUtc(path, FixedTime);
        return path;
    }

    private static void WriteIsoWithContent(string root, string relative, string packageName, uint titleId, string name,
        bool addInvalidContent = false)
    {
        var path = WriteIso(root, relative, 0xFFED2000, 1, 1, 1, 0x32);
        var image = File.ReadAllBytes(path);
        Array.Resize(ref image, 0x20000);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(2048 + 64 + 2), 24);
        WriteEntry(image.AsSpan(2048 + 96, 32), "Content", 5, 128, 0);
        image[2048 + 96 + 12] = 0x10;
        var directories = new[] { "0000000000000000", "FFED2000", "FFFFFFFF" };
        for (int index = 0; index < directories.Length; index++)
        {
            var table = image.AsSpan((5 + index) * 2048, 128);
            WriteEntry(table, directories[index], (uint)(6 + index), 128, 0);
            table[12] = 0x10;
        }
        WriteEntry(image.AsSpan(8 * 2048, 128), packageName, 40, 0xb000, addInvalidContent ? (ushort)16 : (ushort)0);
        if (addInvalidContent)
        {
            WriteEntry(image.AsSpan(8 * 2048 + 64, 64), "truncated", 39, 4, 0);
            "PIRS"u8.CopyTo(image.AsSpan(39 * 2048));
        }
        var package = image.AsSpan(40 * 2048, 0xb000);
        "PIRS"u8.CopyTo(package);
        BinaryPrimitives.WriteUInt32BigEndian(package[0x340..], 0xad0e);
        BinaryPrimitives.WriteUInt32BigEndian(package[0x344..], 2);
        BinaryPrimitives.WriteUInt32BigEndian(package[0x360..], titleId);
        package[0x379] = 0x24;
        Encoding.BigEndianUnicode.GetBytes(name).CopyTo(package[0x411..]);
        File.WriteAllBytes(path, image);
        File.SetLastWriteTimeUtc(path, FixedTime);
    }

    private static void AddInstallerRootFile(string path, string name, bool validUpdate)
    {
        var image = File.ReadAllBytes(path);
        Array.Resize(ref image, 0x40000);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x10000 + 24), 256);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(2048 + 96 + 2), 32);
        WriteEntry(image.AsSpan(2048 + 128, 128), name, 80, 0xb000, 0);
        if (validUpdate)
        {
            var package = image.AsSpan(80 * 2048, 0xb000);
            "PIRS"u8.CopyTo(package);
            BinaryPrimitives.WriteUInt32BigEndian(package[0x340..], 0xad0e);
            BinaryPrimitives.WriteUInt32BigEndian(package[0x344..], 0x000b0000);
            BinaryPrimitives.WriteUInt32BigEndian(package[0x354..], 0x22222222);
            BinaryPrimitives.WriteUInt32BigEndian(package[0x35c..], 2);
            BinaryPrimitives.WriteUInt32BigEndian(package[0x360..], 0x11111111);
            package[0x379] = 0x24;
        }
        File.WriteAllBytes(path, image);
        File.SetLastWriteTimeUtc(path, FixedTime);
    }

    private static void WriteDiscSetIso(string root, string relative, uint titleId, uint mediaId, byte disc,
        uint version, uint[] mediaIds, uint? discSetSize = null, uint discSetOffset = 128, byte payload = 0x31)
    {
        var xex = new byte[256];
        "XEX2"u8.CopyTo(xex);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(20), 2);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(24), 0x00040006);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(28), 64);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(32), 0x000406ff);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(36), discSetOffset);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(64), mediaId);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(68), version);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(76), titleId);
        xex[82] = disc;
        xex[83] = (byte)mediaIds.Length;
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(128), discSetSize ?? (uint)(4 + mediaIds.Length * 16));
        for (int index = 0; index < mediaIds.Length; index++)
            BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(144 + index * 16), mediaIds[index]);
        WriteIso(root, relative, titleId, mediaId, disc, (byte)mediaIds.Length, payload, executableOverride: xex);
    }

    private static byte[] CreateLegacyExecutable(uint title, uint media, byte disc, byte discCount)
    {
        var xex = new byte[64];
        "XEX2"u8.CopyTo(xex);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(24), 0x00040006);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(28), 40);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(40), media);
        BinaryPrimitives.WriteUInt32BigEndian(xex.AsSpan(52), title);
        xex[56] = 0x57;
        xex[57] = 0xA3;
        xex[58] = disc;
        xex[59] = discCount;
        return xex;
    }

    private static byte[] CreateOriginalExecutable(uint titleId, string title)
    {
        var xbe = new byte[0x200];
        "XBEH"u8.CopyTo(xbe);
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x104), 0x10000);
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x118), 0x10180);
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x180), 92);
        BinaryPrimitives.WriteUInt32LittleEndian(xbe.AsSpan(0x188), titleId);
        Encoding.Unicode.GetBytes(title).CopyTo(xbe.AsSpan(0x18c, 80));
        return xbe;
    }

    private static void WriteEntry(Span<byte> table, string name, uint sector, uint size, ushort right)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(table[2..], right);
        BinaryPrimitives.WriteUInt32LittleEndian(table[4..], sector);
        BinaryPrimitives.WriteUInt32LittleEndian(table[8..], size);
        var nameBytes = Encoding.Latin1.GetBytes(name);
        table[13] = checked((byte)nameBytes.Length);
        nameBytes.CopyTo(table[14..]);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}
