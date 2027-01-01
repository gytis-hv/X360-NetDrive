using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Iso;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;
using static X360NetDrive.Server.Tests.GodPackageFixtures;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

/// <summary>The caches that make a restart cheap, and the cleanup that bounds them.</summary>
public sealed class LibraryCacheTests
{
    [Theory]
    [InlineData(0x340)]
    [InlineData(0x360)]
    [InlineData(0x379)]
    [InlineData(0x3a9)]
    public async Task OpenAsync_LooseContentCacheReprobesInvalidCachedHeader(int offset)
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        string source = WriteContentPackage(root, "content", "package", 1, 0x000D0000);
        string cache = Path.Combine(temp.Path, "cache");
        string snapshot;
        using (var first = await GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance, godRoot: root))
            snapshot = first.Snapshot;

        string cachePath = Assert.Single(Directory.GetFiles(cache, "loose-v1-*.json"));
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(cachePath))!;
        byte[] header = Convert.FromBase64String(saved[source]!["Header"]!.GetValue<string>());
        header[offset] = offset == 0x3a9 ? (byte)1 : (byte)0;
        if (offset is 0x340 or 0x360)
            header.AsSpan(offset, 4).Clear();
        saved[source]!["Header"] = Convert.ToBase64String(header);
        await File.WriteAllTextAsync(cachePath, saved.ToJsonString());
        var logger = new RecordingLogger();

        using var repaired = await GameLibrary.OpenAsync(null, null, null, cache, logger, godRoot: root);

        Assert.Equal("content/package", Assert.Single(repaired.ContentPackages).Source);
        Assert.Empty(repaired.Excluded);
        Assert.Equal(snapshot, repaired.Snapshot);
        Assert.Contains(logger.Warnings, warning => warning.Contains("cached STFS header", StringComparison.Ordinal));
        var persisted = JsonNode.Parse(await File.ReadAllTextAsync(cachePath))!;
        Assert.NotEqual(Convert.ToBase64String(header), persisted[source]!["Header"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAsync_LooseContentCacheMergesOverlappingScanUpdates(bool existingEntry)
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        string firstPath = WriteContentPackage(root, "a", "first", 1, 2);
        string secondPath = WriteContentPackage(root, "b", "second", 2, 2);
        string directory = Path.Combine(temp.Path, "cache");
        using var firstFile = new LocalVirtualFile(firstPath);
        using var secondFile = new LocalVirtualFile(secondPath);
        var header = await StfsHeader.TryReadAsync(firstFile, default);
        if (existingEntry)
        {
            var seed = await LooseContentCache.LoadAsync(directory, root, NullLogger.Instance, default);
            seed.Remember(firstFile, header, null);
            await seed.SaveAsync(default);
        }
        var first = await LooseContentCache.LoadAsync(directory, root, NullLogger.Instance, default);
        var second = await LooseContentCache.LoadAsync(directory, root, NullLogger.Instance, default);
        first.Retain([firstPath, secondPath]);
        second.Retain([firstPath, secondPath]);
        first.Remember(firstFile, header, new PackageDisplayMetadata("Fresh display", null, null, "00000000", 0, 0, null));
        second.Remember(secondFile, await StfsHeader.TryReadAsync(secondFile, default), null);

        await Task.WhenAll(first.SaveAsync(default), second.SaveAsync(default));

        var merged = await LooseContentCache.LoadAsync(directory, root, NullLogger.Instance, default);
        Assert.True(merged.TryGet(firstFile, out var firstHeader, out var display));
        Assert.True(merged.TryGet(secondFile, out var secondHeader, out _));
        Assert.Equal(1u, firstHeader!.Value.TitleId);
        Assert.Equal(2u, secondHeader!.Value.TitleId);
        Assert.Equal("Fresh display", display!.Name);
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public async Task OpenAsync_LooseContentCacheReusesMetadataAndInvalidatesChangedFiles()
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        string source = WriteContentPackage(root, "content", "package", 0x12345678, 0x000D0000);
        string cache = Path.Combine(temp.Path, "cache");
        string snapshot;
        using (var first = await GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance, godRoot: root))
            snapshot = first.Snapshot;

        string cachePath = Assert.Single(Directory.GetFiles(cache, "loose-v1-*.json"));
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(cachePath))!;
        saved[source]!["Display"]!["Name"] = "Cached display";
        await File.WriteAllTextAsync(cachePath, saved.ToJsonString());

        using (var warm = await GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance, godRoot: root))
        {
            Assert.Equal("Cached display", Assert.Single(warm.ContentPackages).Display!.Name);
            Assert.Equal(snapshot, warm.Snapshot);
        }

        File.SetLastWriteTimeUtc(source, FixedTime.AddMinutes(1));
        using var changed = await GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance, godRoot: root);
        Assert.Null(Assert.Single(changed.ContentPackages).Display!.Name);
        Assert.NotEqual(snapshot, changed.Snapshot);
    }

    [Fact]
    public async Task OpenAsync_LooseContentCacheReprobesChangedNegativeAndDamagedEntries()
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        WriteIso(root, "a.iso", 1, 2, 1, 1, 0x31);
        string directory = Path.Combine(root, "z");
        Directory.CreateDirectory(directory);
        string source = Path.Combine(directory, "content.iso");
        await File.WriteAllBytesAsync(source, new byte[0xb000]);
        File.SetLastWriteTimeUtc(source, FixedTime);
        string cache = Path.Combine(temp.Path, "cache");
        using (var first = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance,
                   godRoot: root, maxIsos: 1))
            Assert.Empty(first.ContentPackages);

        WriteContentPackage(root, "z", "content.iso", 1, 2);
        File.SetLastWriteTimeUtc(source, FixedTime.AddMinutes(1));
        using (var changed = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance,
                   godRoot: root, maxIsos: 1))
            Assert.Equal("z/content.iso", Assert.Single(changed.ContentPackages).Source);

        string cachePath = Assert.Single(Directory.GetFiles(cache, "loose-v1-*.json"));
        await File.WriteAllTextAsync(cachePath, "{ broken");
        var logger = new RecordingLogger();
        using var repaired = await GameLibrary.OpenAsync(null, root, null, cache, logger,
            godRoot: root, maxIsos: 1);
        Assert.Equal("z/content.iso", Assert.Single(repaired.ContentPackages).Source);
        Assert.Contains(logger.Warnings, warning => warning.Contains("loose-content cache", StringComparison.Ordinal));
        Assert.NotNull(JsonNode.Parse(await File.ReadAllTextAsync(cachePath)));
    }

    [Fact]
    public async Task OpenAsync_LooseContentCacheRejectsIncompleteEntriesAndDropsRemovedFiles()
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        string source = WriteContentPackage(root, "content", "package", 1, 0x000D0000);
        string removed = WriteContentPackage(root, "content", "removed", 2, 0x000D0000);
        string cache = Path.Combine(temp.Path, "cache");
        using (await GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance, godRoot: root)) { }

        string cachePath = Assert.Single(Directory.GetFiles(cache, "loose-v1-*.json"));
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(cachePath))!.AsObject();
        saved[source]!.AsObject().Remove("IsContent");
        await File.WriteAllTextAsync(cachePath, saved.ToJsonString());
        File.Delete(removed);

        using var library = await GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance, godRoot: root);
        Assert.Equal("content/package", Assert.Single(library.ContentPackages).Source);
        var repaired = JsonNode.Parse(await File.ReadAllTextAsync(cachePath))!.AsObject();
        Assert.True(repaired[source]!["IsContent"]!.GetValue<bool>());
        Assert.False(repaired.ContainsKey(removed));
    }

    [Fact]
    public async Task OpenAsync_ConcurrentLooseContentScansPublishValidCaches()
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        WriteContentPackage(root, "a", "arcade", 1, 0x000D0000);
        WriteContentPackage(root, "b", "addon", 1, 2);
        string cache = Path.Combine(temp.Path, "cache");

        var scans = await Task.WhenAll(
            GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance, godRoot: root),
            GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance, godRoot: root));
        using var first = scans[0];
        using var second = scans[1];

        Assert.Equal(first.Snapshot, second.Snapshot);
        Assert.Equal(first.ContentPackages, second.ContentPackages);
        string cachePath = Assert.Single(Directory.GetFiles(cache, "loose-v1-*.json"));
        Assert.NotNull(JsonNode.Parse(await File.ReadAllTextAsync(cachePath)));
        using var reopened = await GameLibrary.OpenAsync(null, null, null, cache, NullLogger.Instance, godRoot: root);
        Assert.Equal(first.ContentPackages, reopened.ContentPackages);
    }

    [Fact]
    public async Task OpenAsync_ReadsIsoMetadataFromItsCacheOnTheNextStart()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "game.iso", 0x12345678, 0x55667788, 1, 1, 0x61, displayTitle: "From the image");
        var cache = Path.Combine(temp.Path, "cache");
        string snapshot;
        using (var first = await OpenRoot(root, cache))
        {
            Assert.Equal("From the image", Assert.Single(first.Games).Title);
            snapshot = first.Snapshot;
        }

        // Only the cache can supply this title, so seeing it proves the image was not read again.
        var entryPath = Assert.Single(Directory.GetFiles(cache, "iso-v1-*.json"));
        var entry = JsonNode.Parse(await File.ReadAllTextAsync(entryPath))!;
        entry["DisplayTitle"] = "From the cache";
        await File.WriteAllTextAsync(entryPath, entry.ToJsonString());

        using var cached = await OpenRoot(root, cache);
        var game = Assert.Single(cached.Games);
        Assert.Equal("From the cache", game.Title);
        Assert.Equal("12345678", game.TitleId);
        Assert.Equal("55667788", game.MediaId);
        Assert.Equal((byte)0x61, await ReadGodPayloadAsync(cached.Root, game.PackagePath));
        Assert.Single(Directory.GetFiles(cache, "*.hashes"));

        // A damaged entry is only a missed shortcut.
        await File.WriteAllTextAsync(entryPath, "{ not json");
        using var reread = await OpenRoot(root, cache);
        Assert.Equal("From the image", Assert.Single(reread.Games).Title);
        Assert.Equal(snapshot, reread.Snapshot);
    }

    [Fact]
    public async Task OpenAsync_AnImageWithContentIsDescribedFromItsCacheAndNothingInItIsReadAgain()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIsoWithContent(root, "disc.iso", "pkg", 0x11111111, "Bonus");
        WriteIso(root, "plain.iso", 0x12345678, 0x55667788, 1, 1, 0x61);
        var cache = Path.Combine(temp.Path, "cache");

        var cold = new ScanProfile();
        string snapshot;
        IReadOnlyList<ImportedContent> content;
        using (var first = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: cold))
        {
            snapshot = first.Snapshot;
            content = first.ContentPackages;
            Assert.Single(first.ContentPackages);
        }
        // The two kinds of entry are kept apart, so a version without tree entries cannot misread one.
        Assert.Single(Directory.GetFiles(cache, "iso-v1-*.json"));
        Assert.Single(Directory.GetFiles(cache, "iso-v2-*.json"));
        Assert.All(cold.Isos, iso => Assert.False(iso.MetadataCached));

        var warm = new ScanProfile();
        using var second = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: warm);

        Assert.All(warm.Isos, iso => Assert.True(iso.MetadataCached, iso.Source));
        Assert.Equal(content, second.ContentPackages);
        Assert.Equal(snapshot, second.Snapshot);
        Assert.Equal(2, Directory.GetFiles(cache, "iso-v?-*.json").Length);
        // The packages come from the entry: the embedded phase has no file to open or read.
        var embedded = warm.Phases.Single(phase => phase.Name == ScanPhases.Embedded);
        Assert.Equal((0L, 0L, 0L), (embedded.Opens, embedded.Reads, embedded.BytesRead));
    }

    [Fact]
    public async Task OpenAsync_WhatIsFoundInAnImageIsTheSameFromItsEntryAsFromTheImage()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIsoWithContent(root, "disc.iso", "pkg", 0x11111111, "Bonus", addInvalidContent: true);
        string update = WriteIso(root, "updated.iso", 0x12345678, 0x55667788, 1, 1, 0x61);
        AddInstallerRootFile(update, "title_update.bin", validUpdate: true);
        string broken = WriteIso(root, "broken-update.iso", 0x12345679, 0x55667789, 1, 1, 0x62);
        AddInstallerRootFile(broken, "title_update2.bin", validUpdate: false);
        var cache = Path.Combine(temp.Path, "cache");

        using var cold = await OpenRoot(root, cache);
        var warm = new ScanProfile();
        using var cached = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: warm);

        Assert.All(warm.Isos, iso => Assert.True(iso.MetadataCached, iso.Source));
        Assert.Equal(3, Directory.GetFiles(cache, "iso-v2-*.json").Length);
        Assert.NotEmpty(cold.Warnings);
        Assert.Contains(cold.Warnings, warning => warning.Reason.Contains("Installer title update is not exposed", StringComparison.Ordinal));
        Assert.Contains(cold.Warnings, warning => warning.Reason.Contains("Unable to inspect installer title update", StringComparison.Ordinal));
        Assert.Contains(cold.Warnings, warning => warning.Reason.Contains("Unable to expose ISO content", StringComparison.Ordinal));
        // Same warnings, same words, same order.
        Assert.Equal(cold.Warnings, cached.Warnings);
        Assert.Equal(cold.ContentPackages, cached.ContentPackages);
        Assert.Equal(cold.Snapshot, cached.Snapshot);
        Assert.Equal(await ReadAllAsync(Assert.IsAssignableFrom<VirtualFile>(cold.Root.Find(Assert.Single(cold.ContentPackages).PackagePath))),
            await ReadAllAsync(Assert.IsAssignableFrom<VirtualFile>(cached.Root.Find(Assert.Single(cached.ContentPackages).PackagePath))));
    }

    [Fact]
    public async Task OpenAsync_AnEntryThatLacksWhatWasFoundInTheImageIsReadFromTheImageAgain()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIsoWithContent(root, "disc.iso", "pkg", 0x11111111, "Bonus");
        var cache = Path.Combine(temp.Path, "cache");
        using (await OpenRoot(root, cache)) { }
        var entryPath = Assert.Single(Directory.GetFiles(cache, "iso-v2-*.json"));
        var entry = JsonNode.Parse(await File.ReadAllTextAsync(entryPath))!.AsObject();
        Assert.True(entry.Remove("Embedded"));
        await File.WriteAllTextAsync(entryPath, entry.ToJsonString());

        var reread = new ScanProfile();
        using (var library = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: reread))
            Assert.Single(library.ContentPackages);
        Assert.False(Assert.Single(reread.Isos).MetadataCached);

        var repaired = new ScanProfile();
        using (var library = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: repaired))
            Assert.Single(library.ContentPackages);
        Assert.True(Assert.Single(repaired.Isos).MetadataCached);
    }

    [Fact]
    public async Task OpenAsync_APackageOutsideTheImageInAnEntryIsAWarningNotAFailure()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIsoWithContent(root, "disc.iso", "pkg", 0x11111111, "Bonus");
        WriteIso(root, "plain.iso", 0x12345678, 0x55667788, 1, 1, 0x61);
        var cache = Path.Combine(temp.Path, "cache");
        using (await OpenRoot(root, cache)) { }
        var entryPath = Assert.Single(Directory.GetFiles(cache, "iso-v2-*.json"));
        var entry = JsonNode.Parse(await File.ReadAllTextAsync(entryPath))!.AsObject();
        entry["Embedded"]!["Findings"]![0]!["Length"] = 1L << 40;
        await File.WriteAllTextAsync(entryPath, entry.ToJsonString());

        using var library = await OpenRoot(root, cache);

        Assert.Equal(2, library.Games.Count);
        Assert.Empty(library.ContentPackages);
        var warning = Assert.Single(library.Warnings, warning => warning.Source.Contains("!/", StringComparison.Ordinal));
        Assert.Equal("disc.iso!/Content/0000000000000000/FFED2000/FFFFFFFF/pkg", warning.Source);
        Assert.StartsWith("Unable to expose ISO content:", warning.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveAsync_KeepsNothingOfAnImageWhoseContentCouldNotBeReadFromTheDisk()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var path = WriteIsoWithContent(root, "disc.iso", "pkg", 0x11111111, "Bonus");
        string cache = Path.Combine(temp.Path, "cache");
        using var file = new LocalVirtualFile(path);
        var iso = await IsoImage.OpenAsync(file, readTitle: true);
        var metadata = new IsoMetadataCache(cache);

        string entry = await metadata.SaveAsync(file, iso, EmbeddedProbe.None, saveable: false, default);
        Assert.False(File.Exists(entry));
        Assert.Null(await metadata.TryLoadAsync(file, default));

        var read = await EmbeddedProbeReader.ReadAsync(iso.Root, default);
        Assert.True(read.Saveable);
        await metadata.SaveAsync(file, iso, read.Probe, read.Saveable, default);
        Assert.NotNull(await metadata.TryLoadAsync(file, default));
    }

    [Fact]
    public async Task OpenAsync_AnImageWithContentIsNotReadForItsTreeWhenItsEntryIsUsed()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var iso = WriteIsoWithContent(root, "disc.iso", "pkg", 0x11111111, "Bonus");
        var cache = Path.Combine(temp.Path, "cache");
        using (var first = await OpenRoot(root, cache))
            Assert.Single(first.ContentPackages);

        // Give the image a second directory that cannot be read. Its size and time are kept, so the entry holds.
        byte[] image = await File.ReadAllBytesAsync(iso);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x10000 + 24), 256);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(2048 + 96 + 2), 32);
        WriteEntry(image.AsSpan(2048 + 128, 64), "Data", 0x7fffff, 128, 0);
        image[2048 + 128 + 12] = 0x10;
        await File.WriteAllBytesAsync(iso, image);
        File.SetLastWriteTimeUtc(iso, FixedTime);
        using var file = new LocalVirtualFile(iso);
        await Assert.ThrowsAsync<InvalidDataException>(() => IsoImage.OpenAsync(file, readTitle: true));

        var warm = new ScanProfile();
        using var library = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: warm);
        Assert.True(Assert.Single(warm.Isos).MetadataCached);
        Assert.Single(library.ContentPackages);
    }

    [Fact]
    public async Task OpenAsync_ADamagedOrUnreadableTreeEntryIsOnlyAMissedShortcut()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var iso = WriteIsoWithContent(root, "disc.iso", "pkg", 0x11111111, "Bonus");
        WriteIso(root, "plain.iso", 0x12345678, 0x55667788, 1, 1, 0x61);
        var cache = Path.Combine(temp.Path, "cache");
        using (await OpenRoot(root, cache)) { }
        var entryPath = Assert.Single(Directory.GetFiles(cache, "iso-v2-*.json"));

        await File.WriteAllTextAsync(entryPath, "{ not json");
        var damaged = new ScanProfile();
        using (var library = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: damaged))
            Assert.Single(library.ContentPackages);
        Assert.False(damaged.Isos.Single(entry => entry.Source == "disc.iso").MetadataCached);
        // Reading the image again repaired the entry.
        var repaired = new ScanProfile();
        using (await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: repaired)) { }
        Assert.True(repaired.Isos.Single(entry => entry.Source == "disc.iso").MetadataCached);

        // An image that no longer has a descriptor where the entry says, but looks unchanged by size and time.
        byte[] image = await File.ReadAllBytesAsync(iso);
        image.AsSpan(0x10000, 20).Clear();
        await File.WriteAllBytesAsync(iso, image);
        File.SetLastWriteTimeUtc(iso, FixedTime);
        using var broken = await OpenRoot(root, cache);
        Assert.Equal("plain.iso", Assert.Single(broken.Games).Source);
        var excluded = Assert.Single(broken.Excluded);
        Assert.Equal("disc.iso", excluded.Source);
        Assert.Contains("XDVDFS", excluded.Reason);
    }

    [Fact]
    public async Task OpenAsync_MetadataCacheIsNotUsedForAnImageThatChanged()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var iso = WriteIso(root, "game.iso", 0x12345678, 0x55667788, 1, 1, 0x61, displayTitle: "First");
        var cache = Path.Combine(temp.Path, "cache");
        using (await OpenRoot(root, cache)) { }

        File.Delete(iso);
        WriteIso(root, "game.iso", 0x12345678, 0x55667799, 1, 1, 0x62, displayTitle: "Second");
        File.SetLastWriteTimeUtc(iso, FixedTime.AddMinutes(1));

        using var library = await OpenRoot(root, cache);
        var game = Assert.Single(library.Games);
        Assert.Equal("Second", game.Title);
        Assert.Equal("55667799", game.MediaId);
    }

    [Fact]
    public async Task OpenAsync_HashIndexSurvivesMovingTheLibrary()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "game.iso", 0x12345678, 0x55667788, 1, 1, 0x61);
        var cache = Path.Combine(temp.Path, "cache");
        string index;
        DateTime built;
        using (await OpenRoot(root, cache))
        {
            index = Assert.Single(Directory.GetFiles(cache, "*.hashes"));
            built = File.GetCreationTimeUtc(index);
        }

        var moved = Path.Combine(temp.Path, "moved", "nested");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        Directory.Move(root, moved);

        using var library = await OpenRoot(moved, cache);
        Assert.Equal(index, Assert.Single(Directory.GetFiles(cache, "*.hashes")));
        // Unix may expose the cache janitor's updated last-write time as creation time.
        if (OperatingSystem.IsWindows())
            Assert.Equal(built, File.GetCreationTimeUtc(index));
        Assert.Equal((byte)0x61, await ReadGodPayloadAsync(library.Root, Assert.Single(library.Games).PackagePath));
    }

    private static string[] Aliases(string cache) => Directory.GetFiles(cache, "iso-alias-*.json");

    [Fact]
    public async Task OpenAsync_AMovedLibraryIsDescribedFromTheEntriesOfItsOldPlace()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "game.iso", 0x12345678, 0x55667788, 1, 1, 0x61, displayTitle: "From the image");
        WriteIsoWithContent(root, "sub/disc.iso", "pkg", 0x11111111, "Bonus");
        var cache = Path.Combine(temp.Path, "cache");
        using (await OpenRoot(root, cache)) { }
        Assert.Equal(2, Aliases(cache).Length);
        // Only the entry can supply this title, so seeing it proves the image was not read again.
        var entryPath = Assert.Single(Directory.GetFiles(cache, "iso-v1-*.json"));
        var entry = JsonNode.Parse(await File.ReadAllTextAsync(entryPath))!;
        entry["DisplayTitle"] = "From the cache";
        await File.WriteAllTextAsync(entryPath, entry.ToJsonString());

        var moved = Path.Combine(temp.Path, "elsewhere", "isos");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        Directory.Move(root, moved);
        var warm = new ScanProfile();
        using (var library = await GameLibrary.OpenAsync(null, moved, null, cache, NullLogger.Instance, profile: warm))
        {
            Assert.All(warm.Isos, iso => Assert.True(iso.MetadataCached, iso.Source));
            Assert.Equal("From the cache", library.Games.Single(game => game.Source == "game.iso").Title);
            // What was found in an image comes out under the image's new place.
            var content = Assert.Single(library.ContentPackages);
            Assert.StartsWith("sub/disc.iso!/Content/", content.Source, StringComparison.Ordinal);
        }
        // The moved images have entries of their own now, and each alias names the new one.
        Assert.Equal(2, Directory.GetFiles(cache, "iso-v1-*.json").Length);
        Assert.Equal(2, Directory.GetFiles(cache, "iso-v2-*.json").Length);
        Assert.Equal(2, Aliases(cache).Length);

        var again = new ScanProfile();
        using (await GameLibrary.OpenAsync(null, moved, null, cache, NullLogger.Instance, profile: again))
            Assert.All(again.Isos, iso => Assert.True(iso.MetadataCached, iso.Source));
        Assert.Equal(4, Directory.GetFiles(cache, "iso-v?-*.json").Length);
    }

    [Fact]
    public async Task OpenAsync_AnImageThatWasRenamedOrChangedIsNotTakenForAMovedOne()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var path = WriteIso(root, "game.iso", 0x12345678, 0x55667788, 1, 1, 0x61, displayTitle: "From the image");
        var cache = Path.Combine(temp.Path, "cache");
        using (await OpenRoot(root, cache)) { }

        string renamed = Path.Combine(root, "other.iso");
        File.Move(path, renamed);
        var afterRename = new ScanProfile();
        using (await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: afterRename))
            Assert.False(Assert.Single(afterRename.Isos).MetadataCached);

        File.SetLastWriteTimeUtc(renamed, FixedTime.AddSeconds(1));
        var afterChange = new ScanProfile();
        using (await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: afterChange))
            Assert.False(Assert.Single(afterChange.Isos).MetadataCached);
    }

    [Fact]
    public async Task OpenAsync_TwoImagesThatAgreeInNameSizeAndTimeButNotInFolderAreNotTakenForEachOther()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "first/disc.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x31);
        WriteIso(root, "second/disc.iso", 0x22222222, 0xBBBB0001, 1, 1, 0x33);
        var cache = Path.Combine(temp.Path, "cache");
        using (await OpenRoot(root, cache)) { }
        Assert.Equal(2, Aliases(cache).Length);

        // Both move, so that only aliases could describe them.
        var moved = Path.Combine(temp.Path, "moved");
        Directory.Move(root, moved);
        var warm = new ScanProfile();
        using var library = await GameLibrary.OpenAsync(null, moved, null, cache, NullLogger.Instance, profile: warm);

        Assert.All(warm.Isos, iso => Assert.True(iso.MetadataCached, iso.Source));
        Assert.Equal("11111111", library.Games.Single(game => game.Source == "first/disc.iso").TitleId);
        Assert.Equal("22222222", library.Games.Single(game => game.Source == "second/disc.iso").TitleId);
    }

    [Fact]
    public async Task OpenAsync_AMovedImageThatIsNotTheOneTheEntryDescribesIsReadAgain()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var path = WriteIso(root, "a/game.iso", 0x12345678, 0x55667788, 1, 1, 0x61, displayTitle: "First game");
        var cache = Path.Combine(temp.Path, "cache");
        using (await OpenRoot(root, cache)) { }

        // Another image of the same size and time that lies where an alias looks for it: a different volume.
        var moved = Path.Combine(temp.Path, "moved");
        Directory.Move(root, moved);
        string other = WriteIso(moved, "a/game.iso", 0x12345678, 0x55667789, 1, 1, 0x62, displayTitle: "Second game");
        var image = await File.ReadAllBytesAsync(other);
        image[0x10000 + 40] = 0x7f; // The volume descriptor carries the time the volume was made.
        await File.WriteAllBytesAsync(other, image);
        File.SetLastWriteTimeUtc(other, FixedTime);

        var profile = new ScanProfile();
        using var library = await GameLibrary.OpenAsync(null, moved, null, cache, NullLogger.Instance, profile: profile);

        Assert.False(Assert.Single(profile.Isos).MetadataCached);
        Assert.Equal("Second game", Assert.Single(library.Games).Title);
    }

    [Fact]
    public async Task OpenAsync_AnEntryWithoutTheCheckOfItsImageIsNeverTakenForAMovedImage()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "a/game.iso", 0x12345678, 0x55667788, 1, 1, 0x61, displayTitle: "From the image");
        var cache = Path.Combine(temp.Path, "cache");
        using (await OpenRoot(root, cache)) { }
        var entryPath = Assert.Single(Directory.GetFiles(cache, "iso-v1-*.json"));
        var entry = JsonNode.Parse(await File.ReadAllTextAsync(entryPath))!.AsObject();
        Assert.True(entry.Remove("Check")); // An entry saved before images were checked.
        await File.WriteAllTextAsync(entryPath, entry.ToJsonString());

        var moved = Path.Combine(temp.Path, "moved");
        Directory.Move(root, moved);
        var profile = new ScanProfile();
        using var library = await GameLibrary.OpenAsync(null, moved, null, cache, NullLogger.Instance, profile: profile);

        Assert.False(Assert.Single(profile.Isos).MetadataCached);
        Assert.Equal("From the image", Assert.Single(library.Games).Title);
    }

    [Fact]
    public async Task OpenAsync_AnAliasThatNamesAnythingButAnEntryOfTheCacheIsIgnored()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        var path = WriteIso(root, "game.iso", 0x12345678, 0x55667788, 1, 1, 0x61, displayTitle: "From the image");
        var cache = Path.Combine(temp.Path, "cache");
        using (await OpenRoot(root, cache)) { }
        // A look-alike entry outside the cache, which an alias must not be able to reach.
        var outside = Path.Combine(temp.Path, "iso-v1-outside.json");
        var forged = JsonNode.Parse(await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(cache, "iso-v1-*.json"))))!;
        forged["DisplayTitle"] = "From outside";
        await File.WriteAllTextAsync(outside, forged.ToJsonString());
        string alias = Assert.Single(Aliases(cache));
        // Moved, so that only the alias could find its entry; and that entry is gone.
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.Move(path, Path.Combine(root, "sub", "game.iso"));
        File.Delete(Assert.Single(Directory.GetFiles(cache, "iso-v1-*.json")));

        string[] names = ["../iso-v1-outside.json", outside, Path.GetFileName(alias), alias, "iso-v1-missing.json", ""];
        foreach (string named in names)
        {
            await File.WriteAllTextAsync(alias, JsonSerializer.Serialize(new { Entry = named }));
            var profile = new ScanProfile();
            using var library = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: profile);
            Assert.False(Assert.Single(profile.Isos).MetadataCached, named);
            Assert.Equal("From the image", Assert.Single(library.Games).Title);
            File.Delete(Assert.Single(Directory.GetFiles(cache, "iso-v1-*.json")));
        }
        foreach (string content in new[] { "{}", "not json", "null" })
        {
            await File.WriteAllTextAsync(alias, content);
            using var library = await OpenRoot(root, cache);
            Assert.Equal("From the image", Assert.Single(library.Games).Title);
            File.Delete(Assert.Single(Directory.GetFiles(cache, "iso-v1-*.json")));
        }
    }

    [Fact]
    public async Task OpenAsync_EntriesSavedWithoutAnAliasGetOneWhenTheyAreUsed()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "game.iso", 0x12345678, 0x55667788, 1, 1, 0x61);
        var cache = Path.Combine(temp.Path, "cache");
        using (await OpenRoot(root, cache)) { }
        File.Delete(Assert.Single(Aliases(cache)));

        var warm = new ScanProfile();
        using (await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, profile: warm))
            Assert.True(Assert.Single(warm.Isos).MetadataCached);

        Assert.Single(Aliases(cache));
    }

    [Fact]
    public void CacheJanitor_RemovesOnlyLongUnusedAndInterruptedCacheFiles()
    {
        using var temp = new TemporaryDirectory();
        var now = DateTime.UtcNow;
        string Write(string name, TimeSpan age)
        {
            string path = Path.Combine(temp.Path, name);
            File.WriteAllBytes(path, [1]);
            File.SetLastWriteTimeUtc(path, now - age);
            return path;
        }
        var used = Write("svod-v1-AA.hashes", TimeSpan.FromDays(400));
        var usedMetadata = Write("iso-v1-AA.json", TimeSpan.FromDays(400));
        var recentlyUnused = Write("svod-v1-BB.hashes", TimeSpan.FromDays(29));
        var longUnused = Write("svod-v1-CC.hashes", TimeSpan.FromDays(31));
        var longUnusedMetadata = Write("iso-v1-CC.json", TimeSpan.FromDays(31));
        var building = Write("svod-0123456789abcdef0123456789abcdef.hashes", TimeSpan.FromHours(2));
        var interrupted = Write("svod-fedcba9876543210fedcba9876543210.hashes", TimeSpan.FromDays(2));
        var interruptedMetadata = Write("iso-v1-DD.json.0123.tmp", TimeSpan.FromDays(2));
        var usedTree = Write("iso-v2-AA.json", TimeSpan.FromDays(400));
        var longUnusedTree = Write("iso-v2-CC.json", TimeSpan.FromDays(31));
        var interruptedTree = Write("iso-v2-DD.json.0123.tmp", TimeSpan.FromDays(2));
        var usedAlias = Write("iso-alias-AA.json", TimeSpan.FromDays(400));
        var longUnusedAlias = Write("iso-alias-CC.json", TimeSpan.FromDays(31));
        var interruptedAlias = Write("iso-alias-DD.json.0123.tmp", TimeSpan.FromDays(2));
        var unrelated = Write("notes.txt", TimeSpan.FromDays(4000));

        CacheJanitor.Sweep(temp.Path, [used, usedMetadata, usedTree, usedAlias], NullLogger.Instance);

        Assert.Equal(
            new[] { used, usedMetadata, usedTree, usedAlias, recentlyUnused, building, unrelated }.Order(),
            Directory.GetFiles(temp.Path).Order());
        Assert.DoesNotContain(new[] { longUnused, longUnusedMetadata, longUnusedTree, longUnusedAlias, interrupted,
            interruptedMetadata, interruptedTree, interruptedAlias }, File.Exists);
        // Use is recorded, so the month is counted from the last library that needed the file.
        Assert.True(now - File.GetLastWriteTimeUtc(used) < TimeSpan.FromMinutes(1));
        Assert.True(now - File.GetLastWriteTimeUtc(usedMetadata) < TimeSpan.FromMinutes(1));
        Assert.True(now - File.GetLastWriteTimeUtc(usedTree) < TimeSpan.FromMinutes(1));

        CacheJanitor.Sweep(Path.Combine(temp.Path, "absent"), [], NullLogger.Instance);
    }

    [Fact]
    public async Task OpenAsync_SweepsUnusedCacheFilesButKeepsItsOwn()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "isos");
        WriteIso(root, "game.iso", 0x12345678, 0x55667788, 1, 1, 0x61);
        var cache = Path.Combine(temp.Path, "cache");
        Directory.CreateDirectory(cache);
        var orphan = Path.Combine(cache, "svod-v1-" + new string('0', 64) + ".hashes");
        File.WriteAllBytes(orphan, [1]);
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-40));

        using var library = await OpenRoot(root, cache);

        Assert.False(File.Exists(orphan));
        Assert.Single(Directory.GetFiles(cache, "*.hashes"));
        Assert.Single(Directory.GetFiles(cache, "iso-v1-*.json"));
    }

    [Fact]
    public async Task LocalVirtualFile_ReleaseClosesTheHandleAndReadingReopensIt()
    {
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "source.bin");
        await File.WriteAllBytesAsync(path, "0123456789"u8.ToArray());
        using var file = new LocalVirtualFile(path);
        var buffer = new byte[4];

        file.Release();
        // Nothing holds the file now: an exclusive open succeeds.
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }

        await file.ReadExactlyAsync(3, buffer);
        Assert.Equal("3456"u8.ToArray(), buffer);
        file.Release();
        file.Release();
        await file.ReadExactlyAsync(6, buffer);
        Assert.Equal("6789"u8.ToArray(), buffer);
    }

    [Fact]
    public async Task LocalVirtualFile_RefusesToReopenAFileThatChanged()
    {
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "source.bin");
        await File.WriteAllBytesAsync(path, "0123456789"u8.ToArray());
        var buffer = new byte[4];

        using (var resized = new LocalVirtualFile(path))
        {
            resized.Release();
            await File.WriteAllBytesAsync(path, "01234567"u8.ToArray());
            var error = await Assert.ThrowsAsync<IOException>(async () => await resized.ReadExactlyAsync(0, buffer));
            Assert.Contains("changed after it was indexed", error.Message);
        }

        using var rewritten = new LocalVirtualFile(path);
        rewritten.Release();
        await File.WriteAllBytesAsync(path, "abcdefgh"u8.ToArray());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        await Assert.ThrowsAsync<IOException>(async () => await rewritten.ReadExactlyAsync(0, buffer));
    }

    [Fact]
    public async Task LocalVirtualFile_CannotBeReadAfterDisposal()
    {
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "source.bin");
        await File.WriteAllBytesAsync(path, new byte[8]);
        var file = new LocalVirtualFile(path);
        file.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await file.ReadExactlyAsync(0, new byte[1]));
    }
}
