using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Fat;
using X360NetDrive.Server.God;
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
    public async Task OpenAsync_OriginalCollisionsKeepBothGamesAndSkipGodProjection()
    {
        using var temp = new TemporaryDirectory();
        var xbe = CreateOriginalExecutable(0x12345678, "Original");
        WriteIso(temp.Path, "a.iso", 0, 0, 0, 0, 0x41, executableOverride: xbe, executableName: "default.xbe");
        WriteIso(temp.Path, "b.iso", 0, 0, 0, 0, 0x42, executableOverride: xbe, executableName: "default.xbe");
        using var library = await OpenRoot(temp.Path, Path.Combine(temp.Path, "cache"), god: true);

        Assert.Empty(library.Excluded);
        Assert.Equal("Games/Original/Original [12345678] (1)/default.xbe", library.Games[0].LaunchPath);
        Assert.Equal("Games/Original/Original [12345678] (2)/default.xbe", library.Games[1].LaunchPath);
        Assert.Equal(new byte[] { 0x41 }, await ReadPayload(library, "Original/Original [12345678] (1)"));
        Assert.Equal(new byte[] { 0x42 }, await ReadPayload(library, "Original/Original [12345678] (2)"));
        Assert.Null(library.Root.Find("Content"));
        Assert.Contains(library.Warnings, warning => warning.Reason.Contains("GOD projection", StringComparison.Ordinal));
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

    private static readonly DateTime FixedTime = new(2022, 1, 2, 3, 4, 6, DateTimeKind.Utc);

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
        string root, string relative, string packageName, uint titleId, uint contentType)
    {
        var parent = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        var dataDir = Path.Combine(parent, packageName + ".data");
        Directory.CreateDirectory(dataDir);
        var header = new byte[0xb000];
        "LIVE"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x340), 0xad0e);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x344), contentType);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x360), titleId);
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
