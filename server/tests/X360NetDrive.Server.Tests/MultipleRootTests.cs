using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

/// <summary>A library spread over several folders, which may be on several disks.</summary>
public sealed class MultipleRootTests
{
    /// <summary>Two roots, each with an image, a GOD package or content that the other does not have.</summary>
    private static (string First, string Second) WriteTwoRoots(string temp)
    {
        string first = Path.Combine(temp, "disk1", "Games");
        string second = Path.Combine(temp, "disk2", "More Games");
        WriteMixedLibraryFixtures(first);
        WriteIso(second, "second/disc.iso", 0x44444444, 0xBBBB0002, 1, 1, 0x32);
        WriteExistingGod(second, "god", "pkg", 0x55555555, 0x7000);
        return (first, second);
    }

    private static string Json<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value);

    [Fact]
    public void Prepare_LabelsRootsOnlyWhenThereAreSeveral()
    {
        using var temp = new TemporaryDirectory();
        string one = Path.Combine(temp.Path, "one");
        string two = Path.Combine(temp.Path, "Two");

        Assert.Equal([(one, (string?)null)], RootLabels.Prepare([one]));
        Assert.Equal([(one, "one"), (two, "Two")], RootLabels.Prepare([one, two]));
        Assert.Equal("one/x/y.iso", RootLabels.Name("one", "x/y.iso"));
        Assert.Equal("x/y.iso", RootLabels.Name(null, "x/y.iso"));
    }

    [Fact]
    public void Prepare_KeepsLabelsApartWhenFoldersShareAName()
    {
        using var temp = new TemporaryDirectory();
        string[] roots = [Path.Combine(temp.Path, "a", "Games"), Path.Combine(temp.Path, "b", "Games"), Path.Combine(temp.Path, "c", "games")];

        Assert.Equal(["Games", "Games-2", "games-3"], RootLabels.Prepare(roots).Select(root => root.Label));
    }

    [Fact]
    public void Prepare_NamesAWholeDriveByItsLetter()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var prepared = RootLabels.Prepare([@"G:\", @"D:\Games"]);

        Assert.Equal(["G", "Games"], prepared.Select(root => root.Label));
        Assert.Equal(@"G:\", prepared[0].Path);
    }

    [Fact]
    public void Prepare_RefusesTheSameFolderTwiceAndAFolderInsideAnother()
    {
        using var temp = new TemporaryDirectory();
        string games = Path.Combine(temp.Path, "Games");

        Assert.Contains("more than once", Assert.Throws<ArgumentException>(() => RootLabels.Prepare([games, games])).Message);
        Assert.Contains("more than once", Assert.Throws<ArgumentException>(() =>
            RootLabels.Prepare([games, games + Path.DirectorySeparatorChar])).Message);
        Assert.Contains("is inside", Assert.Throws<ArgumentException>(() =>
            RootLabels.Prepare([games, Path.Combine(games, "Xbox")])).Message);
        Assert.Contains("is inside", Assert.Throws<ArgumentException>(() =>
            RootLabels.Prepare([Path.Combine(games, "Xbox"), games])).Message);
        // A name that merely begins like another folder's is not inside it.
        Assert.Equal(2, RootLabels.Prepare([games, games + "-more"]).Count);
        Assert.Throws<ArgumentException>(() => RootLabels.Prepare([]));
    }

    [Fact]
    public async Task OpenRootsAsync_NamesEverythingByItsRootAndKeepsRootOrder()
    {
        using var temp = new TemporaryDirectory();
        var (first, second) = WriteTwoRoots(temp.Path);

        using var library = await GameLibrary.OpenRootsAsync([second, first], Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        // Roots in the order given, each sorted within itself.
        Assert.Equal(["More Games/second/disc.iso", "Games/xbox.iso"], library.Games.Select(game => game.Source));
        Assert.Equal(["More Games/god/pkg.data", "Games/imports/legacy.data"], library.GodPackages.Select(package => package.Source));
        Assert.Contains(library.ContentPackages, package => package.Source == "Games/arcade/arcadefile");
        Assert.Equal(3, library.ContentPackages.Count);
        Assert.All(library.ContentPackages, package => Assert.StartsWith("Games/", package.Source));
        Assert.Equal(2, library.Games.Count);
        // Both are exposed in the one volume.
        Assert.Contains(library.Games, game => library.Root.Find(game.PackagePath) is not null);
        Assert.Equal(2, library.Volume.Games.Length);
    }

    [Fact]
    public async Task OpenRootsAsync_OneRootIsExactlyTheLibraryOfThatFolder()
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "library");
        WriteMixedLibraryFixtures(root);
        string cache = Path.Combine(temp.Path, "cache");

        using var before = await GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, godRoot: root);
        using var now = await GameLibrary.OpenRootsAsync([root], cache, NullLogger.Instance);

        // Compared as the manifest shows them: some of the records hold arrays, which compare by reference.
        Assert.Equal(before.Snapshot, now.Snapshot);
        Assert.Equal(Json(before.Games), Json(now.Games));
        Assert.Equal(Json(before.GodPackages), Json(now.GodPackages));
        Assert.Equal(Json(before.ContentPackages), Json(now.ContentPackages));
        Assert.Equal(before.Excluded, now.Excluded);
        Assert.Equal(before.Warnings, now.Warnings);
        Assert.Equal(before.Disk.Length, now.Disk.Length);
        Assert.NotEmpty(now.Games);
        Assert.NotEmpty(now.GodPackages);
        Assert.NotEmpty(now.ContentPackages);
    }

    [Fact]
    public async Task OpenRootsAsync_ARootThatIsMissingStopsTheScanAndSaysWhich()
    {
        using var temp = new TemporaryDirectory();
        var (first, _) = WriteTwoRoots(temp.Path);
        string missing = Path.Combine(temp.Path, "unplugged");

        var error = await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            GameLibrary.OpenRootsAsync([first, missing], Path.Combine(temp.Path, "cache"), NullLogger.Instance));

        Assert.Contains(missing, error.Message);
    }

    [Fact]
    public async Task OpenRootsAsync_ALimitTakesTheFirstImagesOfTheFirstRoots()
    {
        using var temp = new TemporaryDirectory();
        var (first, second) = WriteTwoRoots(temp.Path);

        // What a library of the images done so far is: the same list, cut short.
        using var library = await GameLibrary.OpenRootsAsync([first, second], Path.Combine(temp.Path, "cache"),
            NullLogger.Instance, maxIsos: 1);

        Assert.Equal(["Games/xbox.iso"], library.Games.Select(game => game.Source));
    }

    [Fact]
    public async Task OpenRootsAsync_AFilterSeesTheRootLabel()
    {
        using var temp = new TemporaryDirectory();
        var (first, second) = WriteTwoRoots(temp.Path);

        using var library = await GameLibrary.OpenRootsAsync([first, second], Path.Combine(temp.Path, "cache"),
            NullLogger.Instance, tuning: new ScanTuning { IsoFilter = "more games/" });

        Assert.Equal(["More Games/second/disc.iso"], library.Games.Select(game => game.Source));
    }

    [Fact]
    public async Task OpenRootsAsync_TheSameImageOnTwoDisksIsExposedOnce()
    {
        using var temp = new TemporaryDirectory();
        string first = Path.Combine(temp.Path, "disk1");
        string second = Path.Combine(temp.Path, "disk2");
        WriteIso(first, "game/game.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x31);
        WriteIso(second, "game/game.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x31);

        using var library = await GameLibrary.OpenRootsAsync([first, second], Path.Combine(temp.Path, "cache"), NullLogger.Instance);

        Assert.Equal(["disk1/game/game.iso", "disk2/game/game.iso"], library.Games.Select(game => game.Source));
        // Both are the same game: the first is exposed, and the second is reported as a copy of it.
        Assert.Single(library.Volume.Games);
        Assert.Equal("disk1/game/game.iso", library.Volume.Games[0].Source);
        var copy = Assert.Single(library.Duplicates);
        Assert.Equal(("disk2/game/game.iso", "disk1/game/game.iso"), (copy.Source, copy.CanonicalSource));
    }

    [Fact]
    public void ReadTracer_NamesFilesByTheirRootsLabel()
    {
        using var temp = new TemporaryDirectory();
        string first = Path.Combine(temp.Path, "disk1", "Games");
        string second = Path.Combine(temp.Path, "disk2", "More");
        string trace = Path.Combine(temp.Path, "reads.tsv");
        string elsewhere = Path.Combine(temp.Path, "other", "x.iso");

        using (var tracer = new ReadTracer(trace, [first, second]))
        {
            tracer.Record(Path.Combine(first, "a", "one.iso"), 0, 2048, TimeSpan.Zero);
            tracer.Record(Path.Combine(second, "two.iso"), 4096, 2048, TimeSpan.Zero);
            tracer.Record(elsewhere, 0, 2048, TimeSpan.Zero);
        }

        var files = File.ReadAllLines(trace).Skip(1).Select(line => line.Split('\t')[4]).ToArray();
        Assert.Equal(["Games/a/one.iso", "More/two.iso", elsewhere], files);
    }

    [Fact]
    public void ReadTracer_OneRootNamesFilesByTheirPathUnderIt()
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, "Games");
        string trace = Path.Combine(temp.Path, "reads.tsv");

        using (var tracer = new ReadTracer(trace, root))
            tracer.Record(Path.Combine(root, "a", "one.iso"), 0, 2048, TimeSpan.Zero);

        Assert.Equal("a/one.iso", File.ReadAllLines(trace)[1].Split('\t')[4]);
    }
}
