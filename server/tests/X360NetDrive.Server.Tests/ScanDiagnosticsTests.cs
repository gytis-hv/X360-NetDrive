using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

/// <summary>The settings and timings that let a scan be measured: selecting ISOs, skipping work, profiling.</summary>
public sealed class ScanDiagnosticsTests
{
    private static Task<GameLibrary> Open(string root, string cache, ScanTuning? tuning = null,
        ScanProfile? profile = null, int? maxIsos = null) =>
        GameLibrary.OpenAsync(null, root, null, cache, NullLogger.Instance, godRoot: root, maxIsos: maxIsos,
            tuning: tuning, profile: profile);

    private static string[] SavedIndexes(string cache) =>
        Directory.Exists(cache) ? Directory.GetFiles(cache, "svod-v1-*.hashes") : [];

    private static string Library(TemporaryDirectory temp)
    {
        string root = Path.Combine(temp.Path, "library");
        WriteIso(root, "a.iso", 1, 2, 1, 1, 0x31);
        WriteIso(root, "sub/b.iso", 3, 4, 1, 1, 0x32);
        WriteIso(root, "sub/c.iso", 5, 6, 1, 1, 0x33);
        WriteIso(root, "d.iso", 7, 8, 1, 1, 0x34);
        WriteContentPackage(root, "content", "addon", 1, 2);
        return root;
    }

    // The sorted list is a.iso, d.iso, sub/b.iso, sub/c.iso.
    [Theory]
    [InlineData(null, 0, null, "a.iso,d.iso,sub/b.iso,sub/c.iso")]
    [InlineData(null, 1, null, "d.iso,sub/b.iso,sub/c.iso")]
    [InlineData(null, 1, 2, "d.iso,sub/b.iso")]
    [InlineData("SUB/", 0, null, "sub/b.iso,sub/c.iso")]
    [InlineData("SUB/", 1, null, "sub/c.iso")]
    [InlineData("c.iso", 0, null, "sub/c.iso")]
    [InlineData("nothing matches this", 0, null, "")]
    public async Task OpenAsync_FilterThenSkipThenLimitSelectIsosFromTheSortedList(
        string? filter, int skip, int? limit, string expected)
    {
        using var temp = new TemporaryDirectory();
        string root = Library(temp);

        using var library = await Open(root, Path.Combine(temp.Path, "cache"),
            new ScanTuning { IsoFilter = filter, SkipIsos = skip }, maxIsos: limit);

        Assert.Equal(expected.Length == 0 ? [] : expected.Split(','), library.Games.Select(game => game.Source));
        Assert.Single(library.ContentPackages);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task OpenAsync_OnlyAScanThatSawEveryIsoSweepsTheCache(bool filter, bool skipHashing, bool swept)
    {
        using var temp = new TemporaryDirectory();
        string root = Library(temp);
        string cache = Path.Combine(temp.Path, "cache");
        Directory.CreateDirectory(cache);
        string old = Path.Combine(cache, "svod-v1-" + new string('B', 64) + ".hashes");
        await File.WriteAllBytesAsync(old, [1]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-40));

        using var library = await Open(root, cache,
            new ScanTuning { IsoFilter = filter ? "a.iso" : null, SkipHashing = skipHashing });

        Assert.Equal(!swept, File.Exists(old));
    }

    [Fact]
    public async Task OpenAsync_SkippedHashingReadsNoImageDataAndSavesNoIndex()
    {
        using var temp = new TemporaryDirectory();
        string root = Library(temp);
        string cache = Path.Combine(temp.Path, "cache");

        var placeholder = new ScanProfile();
        using (var library = await Open(root, cache, new ScanTuning { SkipHashing = true }, placeholder))
            Assert.Equal(4, library.Games.Count);
        Assert.Empty(SavedIndexes(cache));
        Assert.Empty(Directory.GetFiles(cache, "*.hashes"));
        Assert.All(placeholder.Isos, iso =>
        {
            Assert.Equal("placeholder", iso.Index);
            Assert.Equal(0, iso.HashedBytes);
        });

        var built = new ScanProfile();
        using (await Open(root, cache, profile: built))
            Assert.All(built.Isos, iso => Assert.Equal("built", iso.Index));
        Assert.Equal(4, SavedIndexes(cache).Length);

        // An index that exists is used even when building one is not wanted.
        var saved = new ScanProfile();
        using (await Open(root, cache, new ScanTuning { SkipHashing = true }, saved))
            Assert.All(saved.Isos, iso => Assert.Equal("saved", iso.Index));
    }

    [Fact]
    public async Task OpenAsync_PlaceholderIndexesKeepDuplicateDetectionAndSnapshotsStable()
    {
        using var temp = new TemporaryDirectory();
        string root = Library(temp);
        var skip = new ScanTuning { SkipHashing = true };

        using var first = await Open(root, Path.Combine(temp.Path, "one"), skip);
        using var second = await Open(root, Path.Combine(temp.Path, "two"), skip);

        Assert.Equal(first.Snapshot, second.Snapshot);
        Assert.Equal(4, first.Catalog.Select(game => game.ContentIdentity).Distinct().Count());
    }

    [Fact]
    public async Task OpenAsync_SkippedGodRootScansOnlyTheIsos()
    {
        using var temp = new TemporaryDirectory();
        string root = Library(temp);
        WriteExistingGod(root, "god", "package", 0x44500802, 0x7000);

        using var full = await Open(root, Path.Combine(temp.Path, "cache"));
        using var isosOnly = await Open(root, Path.Combine(temp.Path, "cache"), new ScanTuning { SkipGodRoot = true });

        Assert.Single(full.GodPackages);
        Assert.Single(full.ContentPackages);
        Assert.Empty(isosOnly.GodPackages);
        Assert.Empty(isosOnly.ContentPackages);
        Assert.Equal(full.Games.Select(game => game.Source), isosOnly.Games.Select(game => game.Source));
    }

    [Fact]
    public async Task OpenAsync_ProfileRecordsEachPhaseAndEachIso()
    {
        using var temp = new TemporaryDirectory();
        string root = Library(temp);
        WriteIso(root, "broken.iso", 9, 9, 1, 1, 0x35, missingXex: true);
        string cache = Path.Combine(temp.Path, "cache");

        var cold = new ScanProfile();
        using (await Open(root, cache, profile: cold)) { }
        var warm = new ScanProfile();
        using (await Open(root, cache, profile: warm)) { }

        Assert.Equal(["ISO discovery", "ISO indexing", "GOD and STFS discovery", "embedded content",
            "cache sweep", "snapshot", "catalog", "volume"], cold.Phases.Select(phase => phase.Name));
        Assert.All(cold.Phases, phase => Assert.True(phase.Milliseconds >= 0));
        // The reads of other tests in this process are counted too, so only a lower bound can be asserted.
        Assert.True(cold.Phases.Single(phase => phase.Name == "ISO indexing").Reads >= 4);
        var broken = cold.Isos.Single(iso => iso.Source == "broken.iso");
        Assert.True(broken.Excluded);
        Assert.Equal("none", broken.Index);

        var indexed = cold.Isos.Where(iso => !iso.Excluded).ToArray();
        Assert.Equal(["a.iso", "d.iso", "sub/b.iso", "sub/c.iso"], indexed.Select(iso => iso.Source));
        Assert.All(indexed, iso =>
        {
            Assert.False(iso.MetadataCached);
            Assert.Equal("built", iso.Index);
            Assert.Equal(iso.SourceBytes, iso.HashedBytes);
            Assert.True(iso.TotalMs >= iso.MetadataMs);
        });
        Assert.All(warm.Isos.Where(iso => !iso.Excluded), iso =>
        {
            Assert.True(iso.MetadataCached);
            Assert.Equal("saved", iso.Index);
            Assert.Equal(0, iso.HashedBytes);
        });
    }

    [Fact]
    public async Task OpenAsync_LogsEachIsoAsItFinishesWhenAsked()
    {
        using var temp = new TemporaryDirectory();
        string root = Library(temp);
        var logger = new ListLogger();

        using var library = await GameLibrary.OpenAsync(null, root, null, Path.Combine(temp.Path, "cache"), logger,
            godRoot: root, logTimings: true, profile: new ScanProfile { LogEachIso = true });

        Assert.Equal(4, logger.Messages.Count(message => message.StartsWith("Indexed ISO ", StringComparison.Ordinal)));
        Assert.Contains(logger.Messages, message => message.StartsWith("Scan phase ISO indexing: ", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.StartsWith("Scan phase volume: ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(ScanTuning.MaxHashWorkers)]
    public async Task OpenAsync_AnyNumberOfHashWorkersGivesTheSameLibrary(int workers)
    {
        using var temp = new TemporaryDirectory();
        string root = Library(temp);

        using var single = await Open(root, Path.Combine(temp.Path, "single"));
        using var many = await Open(root, Path.Combine(temp.Path, "many"), new ScanTuning { HashWorkers = workers });

        Assert.Equal(single.Snapshot, many.Snapshot);
        Assert.Equal(single.Catalog.Select(game => game.ContentIdentity), many.Catalog.Select(game => game.ContentIdentity));
        Assert.Equal(4, SavedIndexes(Path.Combine(temp.Path, "many")).Length);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(ScanTuning.MaxHashWorkers + 1, 0)]
    [InlineData(1, -1)]
    public async Task OpenAsync_RefusesTuningItCannotHonour(int workers, int skip)
    {
        using var temp = new TemporaryDirectory();
        string root = Library(temp);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Open(root, Path.Combine(temp.Path, "cache"),
            new ScanTuning { HashWorkers = workers, SkipIsos = skip }));
    }

    [Fact]
    public void ScanReport_ShowsPhasesIsosAndRunsSideBySide()
    {
        var phases = new[]
        {
            new PhaseTiming("ISO indexing", 1500, 3, 40, 2 * 1048576),
            new PhaseTiming("snapshot", 12, 0, 0, 0)
        };
        var isos = new[]
        {
            new IsoTiming("slow.iso", 8 * 1048576, false, false, "built", 100, 1400, 20, 1380, 1500, 8 * 1048576),
            new IsoTiming("fast.iso", 8 * 1048576, false, true, "saved", 3, 2, 0, 0, 5, 0)
        };
        var first = new ScanRun(1, 1600, 2, 0, 0, 0, 0, 1048576, 1, phases, isos);
        var second = first with { Number = 2, ElapsedMs = 20, Phases = [phases[0] with { Milliseconds = 8 }] };

        string run = ScanReport.FormatRun(first, 2);
        string comparison = ScanReport.FormatComparison([first, second]);

        Assert.Contains("Scan 1/2: 1600 ms", run);
        Assert.Contains("ISO indexing", run);
        Assert.Contains("metadata 1 cached / 1 read", run);
        Assert.Contains("1 saved / 1 built / 0 placeholder", run);
        Assert.True(run.IndexOf("slow.iso", StringComparison.Ordinal) > 0);
        Assert.True(run.IndexOf("slow.iso", StringComparison.Ordinal) < run.IndexOf("fast.iso", StringComparison.Ordinal));
        string[] lines = comparison.Split(Environment.NewLine);
        Assert.Contains(lines, line => line.StartsWith("ISO indexing", StringComparison.Ordinal) &&
            line.Contains("1500", StringComparison.Ordinal) && line.EndsWith("8", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith("total", StringComparison.Ordinal) && line.EndsWith("20", StringComparison.Ordinal));
    }

    [Fact]
    public void ScanReport_WritesJsonThatNamesTheOptionsAndEveryRun()
    {
        var options = ServerOptions.Parse(["--scan-only", "--scan-filter", "halo", "--scan-no-hash"]);
        var run = new ScanRun(1, 5, 1, 0, 0, 0, 0, 0, 0, [new PhaseTiming("snapshot", 1, 0, 0, 0)],
            [new IsoTiming("a.iso", 10, false, true, "placeholder", 1, 1, 0, 0, 2, 0)]);

        using var json = JsonDocument.Parse(ScanReport.ToJson(options, [run]));

        var root = json.RootElement;
        Assert.Equal("halo", root.GetProperty("options").GetProperty("scanFilter").GetString());
        Assert.True(root.GetProperty("options").GetProperty("scanNoHash").GetBoolean());
        Assert.True(root.GetProperty("machine").GetProperty("processorCount").GetInt32() > 0);
        var only = Assert.Single(root.GetProperty("runs").EnumerateArray());
        Assert.Equal("snapshot", only.GetProperty("phases")[0].GetProperty("name").GetString());
        Assert.Equal("a.iso", only.GetProperty("isos")[0].GetProperty("source").GetString());
    }

    [Fact]
    public async Task LocalVirtualFile_CountsItsOpensAndReads()
    {
        using var temp = new TemporaryDirectory();
        string path = Path.Combine(temp.Path, "file.bin");
        await File.WriteAllBytesAsync(path, new byte[8192]);
        var before = SourceIo.Take();

        using (var file = new LocalVirtualFile(path))
        {
            await file.ReadExactlyAsync(0, new byte[100]);
            await file.ReadExactlyAsync(4096, new byte[200]);
        }

        // Other tests run at the same time and are counted too: the totals are at least this test's own.
        var used = SourceIo.Take() - before;
        Assert.True(used.Opens >= 1);
        Assert.True(used.Reads >= 2);
        Assert.True(used.Bytes >= 300);
    }

    [Fact]
    public void ReadTracer_WritesOnlyShortReadsWithPathsRelativeToTheLibrary()
    {
        using var temp = new TemporaryDirectory();
        string library = Path.Combine(temp.Path, "library");
        string trace = Path.Combine(temp.Path, "out", "trace.tsv");
        var tracer = new ReadTracer(trace, library);

        tracer.Record(Path.Combine(library, "games", "a.iso"), 65536, 2048, TimeSpan.FromMilliseconds(12.5));
        tracer.Record(Path.Combine(library, "b.iso"), 0, ReadTracer.LargestTracedRead, TimeSpan.FromMilliseconds(1));
        tracer.Dispose();
        // A read still in flight when tracing ends is dropped, not a failure.
        tracer.Record(Path.Combine(library, "c.iso"), 0, 16, TimeSpan.Zero);

        string[] lines = File.ReadAllLines(trace);
        Assert.Equal("started_ms\tduration_ms\toffset\tlength\tfile", lines[0]);
        string line = Assert.Single(lines.Skip(1));
        string[] fields = line.Split('\t');
        Assert.Equal("12.500", fields[1]);
        Assert.Equal(["65536", "2048", "games/a.iso"], fields[2..]);
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        private readonly List<string> messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (messages)
                    return [.. messages];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (messages)
                messages.Add(formatter(state, exception));
        }
    }
}
