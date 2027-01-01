using X360NetDrive.Server.Library;

namespace X360NetDrive.Server.Tests;

public sealed class ServerOptionsTests
{
    [Fact]
    public void Parse_DefaultsToCurrentDirectoryWhenNoSourceIsProvided()
    {
        var options = ServerOptions.Parse([]);

        Assert.Equal(Environment.CurrentDirectory, options.LibraryRoot);
        Assert.Equal(Path.Combine(Environment.CurrentDirectory, ".cache"), options.CacheDirectory);
    }

    [Fact]
    public void Parse_DefaultsToCurrentDirectoryWhenCacheIsTheOnlyOption()
    {
        var options = ServerOptions.Parse(["--cache", "C:\\cache"]);

        Assert.Equal(Environment.CurrentDirectory, options.LibraryRoot);
        Assert.Equal("C:\\cache", options.CacheDirectory);
    }

    [Fact]
    public void Parse_ReadsALibraryRoot()
    {
        var options = ServerOptions.Parse(["--library-root", "D:\\Games"]);

        Assert.Equal("D:\\Games", options.LibraryRoot);
        Assert.Empty(options.HostArguments);
        Assert.Equal(Path.Combine(Environment.CurrentDirectory, ".cache"), options.CacheDirectory);
    }

    [Fact]
    public void Parse_ReadsEveryOptionInEitherSpelling()
    {
        var options = ServerOptions.Parse(["--library-root=games", "--cache=C:\\cache",
            "--urls=http://0.0.0.0:8081"]);

        Assert.Equal("games", options.LibraryRoot);
        Assert.Equal("C:\\cache", options.CacheDirectory);
        Assert.Equal(["--urls", "http://0.0.0.0:8081"], options.HostArguments);
    }

    [Fact]
    public void Parse_ReadsBoundedScanOptions()
    {
        var options = ServerOptions.Parse(["--scan-only", "--scan-workers=4", "--scan-max-isos", "0", "--scan-timings"]);

        Assert.True(options.ScanOnly);
        Assert.Equal(4, options.ScanWorkers);
        Assert.Equal(0, options.ScanMaxIsos);
        Assert.True(options.ScanTimings);
        Assert.Empty(options.HostArguments);
    }

    [Fact]
    public void Parse_ReadsEveryScanDiagnosticOption()
    {
        var options = ServerOptions.Parse(["--scan-only", "--scan-filter=Halo 3", "--scan-skip-isos", "4",
            "--scan-max-isos", "2", "--scan-repeat", "3", "--scan-no-hash", "--scan-no-god", "--scan-hash-workers=2",
            "--scan-report", "scan.json", "--scan-fresh-cache", "--scan-trace-reads", "reads.tsv", "--scan-plain",
            "--scan-single-hash-gate"]);

        Assert.Equal("Halo 3", options.ScanFilter);
        Assert.Equal(4, options.ScanSkipIsos);
        Assert.Equal(2, options.ScanMaxIsos);
        Assert.Equal(3, options.ScanRepeat);
        Assert.True(options.ScanNoHash);
        Assert.True(options.ScanNoGod);
        Assert.Equal(2, options.ScanHashWorkers);
        Assert.Equal("scan.json", options.ScanReport);
        Assert.True(options.ScanFreshCache);
        Assert.Equal("reads.tsv", options.ScanTraceReads);
        Assert.True(options.ScanPlain);
        Assert.True(options.ScanSingleHashGate);
        var tuning = options.ToTuning();
        Assert.Equal((2, "Halo 3", 4, true, true), (tuning.HashWorkers, tuning.IsoFilter, tuning.SkipIsos, tuning.SkipHashing, tuning.SkipGodRoot));
        // Every path is on "one disk", so images take turns whichever disks they are on.
        Assert.Equal(tuning.DriveOf!(@"D:\a.iso"), tuning.DriveOf!(@"G:\b.iso"));
    }

    [Fact]
    public void Parse_TakesScanCachedReadsForTheServerAndForScanOnly()
    {
        Assert.False(ServerOptions.Parse([]).ToTuning().CachedReads);
        Assert.True(ServerOptions.Parse(["--scan-cached-reads"]).ToTuning().CachedReads);
        Assert.True(ServerOptions.Parse(["--scan-only", "--scan-cached-reads"]).ToTuning().CachedReads);
        Assert.Throws<ArgumentException>(() => ServerOptions.Parse(["--scan-cached-reads=true"]));
    }

    [Fact]
    public void Parse_ScansAsTheyAlwaysWereWithoutDiagnosticOptions()
    {
        var options = ServerOptions.Parse(["--scan-only"]);

        Assert.Null(options.ScanFilter);
        Assert.Equal(0, options.ScanSkipIsos);
        Assert.Equal(1, options.ScanRepeat);
        Assert.False(options.ScanNoHash);
        Assert.False(options.ScanNoGod);
        Assert.False(options.ScanFreshCache);
        Assert.Null(options.ScanReport);
        Assert.Null(options.ScanTraceReads);
        Assert.False(options.ScanPlain);
        Assert.False(options.ScanSingleHashGate);
        Assert.Equal(new ScanTuning(), options.ToTuning());
    }

    [Fact]
    public void Parse_TakesSeveralLibraryRootsInTheOrderGiven()
    {
        var options = ServerOptions.Parse(["--library-root", "D:\\Games", "--cache", "c", "--library-root=G:\\Xbox\\Games", "--library-root", "H:\\More"]);

        Assert.Equal("D:\\Games", options.LibraryRoot);
        Assert.Equal(["D:\\Games", "G:\\Xbox\\Games", "H:\\More"], options.LibraryRoots);
        Assert.Equal(["D:\\Games"], ServerOptions.Parse(["--library-root", "D:\\Games"]).LibraryRoots);
        Assert.Equal([Environment.CurrentDirectory], ServerOptions.Parse([]).LibraryRoots);
    }

    [Fact]
    public void Parse_RefusesLibraryRootsThatOverlap()
    {
        Assert.Contains("more than once", Assert.Throws<ArgumentException>(() =>
            ServerOptions.Parse(["--library-root", "games", "--library-root", "games"])).Message);
        Assert.Contains("is inside", Assert.Throws<ArgumentException>(() =>
            ServerOptions.Parse(["--library-root", "games", "--library-root", Path.Combine("games", "xbox")])).Message);
        Assert.Contains("needs a value", Assert.Throws<ArgumentException>(() =>
            ServerOptions.Parse(["--library-root", "games", "--library-root"])).Message);
    }

    [Fact]
    public void Parse_ServesWhileIndexingOnlyWhenAsked()
    {
        Assert.False(ServerOptions.Parse([]).ServeWhileIndexing);
        Assert.False(ServerOptions.Parse(["--scan-only"]).ServeWhileIndexing);

        var options = ServerOptions.Parse(["--library-root", "lib", "--serve-while-indexing", "--urls", "http://localhost:5000"]);

        Assert.True(options.ServeWhileIndexing);
        Assert.Equal("lib", options.LibraryRoot);
    }

    [Fact]
    public void Parse_AllowsHashWorkersForAServer() =>
        Assert.Equal(4, ServerOptions.Parse(["--scan-hash-workers", "4", "--urls", "http://localhost:5000"]).ScanHashWorkers);

    [Theory]
    [InlineData("http://192.168.1.50:8081")]
    [InlineData("http://*:8081;http://localhost:5000")]
    public void Parse_PassesPlainHttpAddressesToTheHost(string urls) =>
        Assert.Equal(["--urls", urls], ServerOptions.Parse(["--library-root", "lib", "--urls", urls]).HostArguments);

    [Theory]
    [InlineData("Unknown option --god-only", "--library-root", "lib", "--god-only", "true")]
    [InlineData("Unknown option --Library-Root", "--Library-Root", "lib")]
    [InlineData("Unexpected argument 'lib'", "lib")]
    [InlineData("Unexpected argument '-pi'", "--library-root", "lib", "-pi", "192.168.1.60")]
    [InlineData("--cache needs a value", "--library-root", "lib", "--cache")]
    [InlineData("--cache needs a value", "--library-root", "lib", "--cache=")]
    [InlineData("--cache needs a value", "--library-root", "lib", "--cache", "--urls", "http://localhost:5000")]
    [InlineData("--urls: '8081' is not an address", "--library-root", "lib", "--urls", "8081")]
    [InlineData("--urls: 'https://localhost:8443' is not an address", "--library-root", "lib", "--urls", "http://localhost:8081;https://localhost:8443")]
    [InlineData("Unknown option --pi", "--pi", "192.168.1.60")]
    [InlineData("Unknown option --key-file", "--key-file", "key.txt")]
    [InlineData("Unknown option --iso", "--iso", "a.iso")]
    [InlineData("Unknown option --iso-root", "--iso-root", "isos")]
    [InlineData("Unknown option --god-root", "--god-root", "god")]
    [InlineData("Unknown option --title", "--title", "A Game")]
    [InlineData("--scan-only does not take a value", "--scan-only=true")]
    [InlineData("--scan-only was given more than once", "--scan-only", "--scan-only")]
    [InlineData("--scan-max-isos requires --scan-only", "--scan-max-isos", "1")]
    [InlineData("--urls cannot be used with --scan-only", "--scan-only", "--urls", "http://localhost:5000")]
    [InlineData("--scan-workers must be an integer", "--scan-workers", "0")]
    [InlineData("--scan-workers must be an integer", "--scan-workers", "65")]
    [InlineData("--scan-workers must be an integer", "--scan-workers", "abc")]
    [InlineData("--scan-max-isos must be an integer", "--scan-only", "--scan-max-isos", "-1")]
    [InlineData("--scan-filter requires --scan-only", "--scan-filter", "halo")]
    [InlineData("--scan-skip-isos requires --scan-only", "--scan-skip-isos", "1")]
    [InlineData("--scan-repeat requires --scan-only", "--scan-repeat", "2")]
    [InlineData("--scan-plain requires --scan-only", "--scan-plain")]
    [InlineData("--scan-single-hash-gate requires --scan-only", "--scan-single-hash-gate")]
    [InlineData("--serve-while-indexing cannot be used with --scan-only", "--scan-only", "--serve-while-indexing")]
    [InlineData("--serve-while-indexing does not take a value", "--serve-while-indexing=true")]
    [InlineData("--serve-while-indexing was given more than once", "--serve-while-indexing", "--serve-while-indexing")]
    [InlineData("--scan-no-hash requires --scan-only", "--scan-no-hash")]
    [InlineData("--scan-no-god requires --scan-only", "--scan-no-god")]
    [InlineData("--scan-fresh-cache requires --scan-only", "--scan-fresh-cache")]
    [InlineData("--scan-report requires --scan-only", "--scan-report", "scan.json")]
    [InlineData("--scan-trace-reads requires --scan-only", "--scan-trace-reads", "reads.tsv")]
    [InlineData("--scan-fresh-cache cannot be used with --cache", "--scan-only", "--scan-fresh-cache", "--cache", "c")]
    [InlineData("--scan-no-hash does not take a value", "--scan-only", "--scan-no-hash=true")]
    [InlineData("--scan-repeat must be an integer from 1 to 100", "--scan-only", "--scan-repeat", "0")]
    [InlineData("--scan-repeat must be an integer from 1 to 100", "--scan-only", "--scan-repeat", "101")]
    [InlineData("--scan-hash-workers must be an integer from 1 to 16", "--scan-hash-workers", "0")]
    [InlineData("--scan-hash-workers must be an integer from 1 to 16", "--scan-hash-workers", "17")]
    [InlineData("--scan-skip-isos must be an integer", "--scan-only", "--scan-skip-isos", "-1")]
    [InlineData("--scan-filter needs a value", "--scan-only", "--scan-filter")]
    [InlineData("--scan-report needs a value", "--scan-only", "--scan-report", "--scan-timings")]
    public void Parse_RefusesWhatItCannotHonour(string expected, params string[] arguments) =>
        Assert.Contains(expected, Assert.Throws<ArgumentException>(() => ServerOptions.Parse(arguments)).Message);
}
