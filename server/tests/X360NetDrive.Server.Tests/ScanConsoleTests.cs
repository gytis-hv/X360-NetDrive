using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Rendering;
using X360NetDrive.Server.Cli;
using X360NetDrive.Server.Library;

namespace X360NetDrive.Server.Tests;

/// <summary>How a scan looks on a terminal and how it falls back when there is none.</summary>
public sealed partial class ScanConsoleTests
{
    private sealed class Terminal(TextWriter writer, int width = 100) : IAnsiConsoleOutput
    {
        public TextWriter Writer { get; } = writer;
        public bool IsTerminal => true;
        public int Width => width;
        public int Height => 40;
        public void SetEncoding(Encoding encoding) { }
    }

    /// <summary>A console that writes plain text of a fixed width, as a log file or a pipe would get it.</summary>
    private static (IAnsiConsole Console, StringWriter Out) Plain(int width = 100)
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            EnvironmentVariables = new(),
            Out = new AnsiConsoleOutput(writer)
        });
        console.Profile.Width = width;
        return (console, writer);
    }

    /// <summary>A console that behaves like a terminal: colours, cursor control and live updates.</summary>
    private static (IAnsiConsole Console, StringWriter Out) Live(int width = 100)
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            ColorSystem = ColorSystemSupport.Standard,
            Interactive = InteractionSupport.Yes,
            EnvironmentVariables = new(),
            Out = new Terminal(writer, width)
        });
        console.Profile.Width = width;
        return (console, writer);
    }

    private static string Render(IRenderable renderable, int width = 100)
    {
        var (console, writer) = Plain(width);
        console.Write(renderable);
        return writer.ToString();
    }

    [GeneratedRegex("\u001b\\[[0-9;?]*[A-Za-z]")]
    private static partial Regex Escapes();

    private static string WithoutEscapes(string text) => Escapes().Replace(text, "");

    private static ScanProgress ProgressWithWork(out ScanProgress.Activity hashing)
    {
        var progress = new ScanProgress();
        progress.Begin(10, 1000L << 30);
        progress.Enter("done.iso", 100L << 30).Dispose();
        progress.Enter("also done.iso", 100L << 30).Dispose();
        progress.Enter("cached.iso", 100L << 30).Dispose();
        hashing = progress.Enter("Halo 3 [Disc 1] [USA].iso", 8L << 30);
        hashing.Queued(8L << 30);
        hashing.Started();
        Thread.Sleep(80);
        hashing.Scanned(2L << 30);
        var queued = progress.Enter("sub/queued.iso", 7L << 30);
        queued.Queued(7L << 30);
        progress.Enter("sub/opening.iso", 6L << 30);
        return progress;
    }

    private static ScanProfile ProfileInIndexing()
    {
        var profile = new ScanProfile();
        profile.Begin();
        profile.Mark(ScanPhases.Discovery);
        return profile;
    }

    [Fact]
    public void Live_ShowsHowFarTheScanHasComeAndWhatItIsReading()
    {
        var progress = ProgressWithWork(out _);
        var messages = new MessageLog();
        messages.CreateLogger("x").LogWarning("Excluded ISO [bad].iso: not an Xbox image");

        string text = Render(ScanDisplay.Live(@"G:\Xbox\Games", progress.Snapshot(), ProfileInIndexing(),
            messages.Recent(5), 100, unicode: false));

        Assert.Contains(@"Scanning G:\Xbox\Games", text);
        Assert.Contains("3/10 (30%)", text);
        Assert.Contains("GB of 1000 GB", text);
        Assert.Contains("ISO indexing (2 of 8)", text);
        Assert.Contains("left (estimate)", text);
        Assert.Contains("/s", text);
        Assert.Contains("hashing", text);
        Assert.Contains("queued", text);
        Assert.Contains("opening", text);
        // Names and messages are shown as they are, even where they look like markup.
        Assert.Contains("Halo 3 [Disc 1] [USA].iso", text);
        Assert.Contains("Excluded ISO [bad].iso", text);
        // Hashing comes before queued, which comes before opening.
        Assert.True(text.IndexOf("Halo 3", StringComparison.Ordinal) < text.IndexOf("sub/queued.iso", StringComparison.Ordinal));
        Assert.True(text.IndexOf("sub/queued.iso", StringComparison.Ordinal) < text.IndexOf("sub/opening.iso", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    public void Live_FormatsProgressConsistentlyAcrossCultures(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var progress = new ScanProgress();
            progress.Begin(2, 2000);
            progress.Enter("one.iso", 1000).Dispose();

            string text = Render(ScanDisplay.Live("lib", progress.Snapshot(), new ScanProfile(), [], 100, unicode: false));

            Assert.Contains("1/2 (50%)", text);
            Assert.Contains("of 2.0 KB (50%)", text);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Live_SaysSoWhenNoImageNeedsHashing()
    {
        var progress = new ScanProgress();
        progress.Begin(2, 2000);
        progress.Enter("a.iso", 1000).Dispose();

        string text = Render(ScanDisplay.Live("lib", progress.Snapshot(), new ScanProfile(), [], 100, unicode: true));

        Assert.Contains("saved indexes are used", text);
        Assert.Contains("starting", text);
        Assert.Contains("█", text);
    }

    [Fact]
    public void Live_KeepsLongNamesWithinTheirColumn()
    {
        var progress = new ScanProgress();
        progress.Begin(1, 1 << 30);
        progress.Enter(new string('x', 40) + "/" + new string('y', 200) + ".iso", 1 << 30);

        string text = Render(ScanDisplay.Live("lib", progress.Snapshot(), new ScanProfile(), [], 80, unicode: false), 80);

        Assert.All(text.Split('\n'), line => Assert.True(line.TrimEnd('\r').Length <= 80, line));
        Assert.Contains("…", text);
    }

    [Fact]
    public void Live_ShowsAtMostEightImagesAndCountsTheRest()
    {
        var progress = new ScanProgress();
        progress.Begin(12, 12L << 30);
        for (int i = 0; i < 12; i++)
            progress.Enter($"game{i:D2}.iso", 1L << 30);

        string text = Render(ScanDisplay.Live("lib", progress.Snapshot(), new ScanProfile(), [], 100, unicode: false));

        Assert.Contains("game07.iso", text);
        Assert.DoesNotContain("game08.iso", text);
        Assert.Contains("and 4 more", text);
    }

    private static ScanRun Run(int number, double ms, params PhaseTiming[] phases) =>
        new(number, ms, 3, 1, 2, 1, 2, 5L << 20, 4, phases,
        [
            new IsoTiming("slow [x].iso", 2L << 30, false, false, "built", 900, 4000, 10, 3900, 4900, 2L << 30),
            new IsoTiming("quick.iso", 1L << 30, false, true, "saved", 5, 1, 0, 0, 6, 0)
        ]);

    [Fact]
    public void Summary_ListsFindingsAndWhereTheTimeWent()
    {
        var run = Run(1, 5200, new PhaseTiming("ISO discovery", 120, 0, 0, 0),
            new PhaseTiming("ISO indexing", 4900, 9, 70, 3 * 1048576));

        string text = Render(ScanDisplay.Summary(run, 1, detailed: false, unicode: false));

        Assert.Contains("Scanned in 5.2 s", text);
        Assert.Contains("3 ISO game(s)", text);
        Assert.Contains("1 excluded", text);
        Assert.Contains("2 warning(s)", text);
        Assert.Contains("1 built", text);
        Assert.Contains("ISO indexing", text);
        Assert.Contains("4.9 s", text);
        Assert.Contains("3.0", text);
        Assert.DoesNotContain("slowest", text);
    }

    [Fact]
    public void Summary_WithDetailNamesTheSlowestIsos()
    {
        var run = Run(2, 5200, new PhaseTiming("ISO indexing", 4900, 9, 70, 1048576));

        string text = Render(ScanDisplay.Summary(run, 3, detailed: true, unicode: false));

        Assert.Contains("Scan 2/3", text);
        Assert.Contains("slowest ISOs", text);
        Assert.Contains("slow [x].iso", text);
        Assert.True(text.IndexOf("slow [x].iso", StringComparison.Ordinal) < text.IndexOf("quick.iso", StringComparison.Ordinal));
    }

    [Fact]
    public void Comparison_PutsScansSideBySideAndSaysHowMuchFasterTheLastWas()
    {
        var cold = Run(1, 13600, new PhaseTiming("ISO indexing", 9600, 0, 0, 0), new PhaseTiming("embedded content", 2600, 0, 0, 0));
        var warm = Run(2, 680, new PhaseTiming("ISO indexing", 400, 0, 0, 0), new PhaseTiming("embedded content", 100, 0, 0, 0));

        string text = Render(ScanDisplay.Comparison([cold, warm]));

        Assert.Contains("scan 1", text);
        Assert.Contains("scan 2", text);
        Assert.Contains("24.0x faster", text);
        Assert.Contains("20.0x faster", text);
        Assert.Contains("total", text);
    }

    [Fact]
    public void Problems_ListsWhatWasLeftOutAndSaysHowManyMoreThereAre()
    {
        var excluded = Enumerable.Range(0, 20).Select(i => new ExcludedSource($"bad{i}.iso", "Not an XDVDFS image")).ToArray();
        Assert.Null(ScanDisplay.Problems([], [], 100));

        string text = Render(ScanDisplay.Problems(excluded, [new LibraryWarning("w.iso", "Title truncated")], 100)!);

        Assert.Contains("excluded", text);
        Assert.Contains("bad14.iso", text);
        Assert.DoesNotContain("bad15.iso", text);
        Assert.Contains("and 6 more", text);
    }

    [Theory]
    [InlineData(0.0, 4, "----")]
    [InlineData(0.5, 4, "##--")]
    [InlineData(1.0, 4, "####")]
    [InlineData(7.0, 4, "####")]
    [InlineData(-3.0, 4, "----")]
    [InlineData(double.NaN, 4, "----")]
    public void Bar_FillsTheShareAndClampsWhatIsOutOfRange(double fraction, int width, string expected) =>
        Assert.Equal(expected, Regex.Replace(ScanDisplay.Bar(fraction, unicode: false, "green", width), @"\[[a-z/]*\]", ""));

    [Fact]
    public void Shorten_KeepsBothEndsOfALongText()
    {
        Assert.Equal("short.iso", ScanDisplay.Shorten("short.iso", 20));
        string shortened = ScanDisplay.Shorten("Halo/Halo 3/Halo 3 - Disc 1 (USA).iso", 21);
        Assert.Equal(21, shortened.Length);
        Assert.StartsWith("Halo/Halo ", shortened);
        Assert.EndsWith("(USA).iso", shortened);
        Assert.Contains("…", shortened);
    }

    [Fact]
    public async Task RunAsync_OnATerminalDrawsTheScanAndReturnsItsResult()
    {
        var (console, output) = Live();
        var scanConsole = new ScanConsole(console, plain: false);
        Assert.True(scanConsole.IsLive);
        var progress = new ScanProgress();
        var profile = new ScanProfile();
        profile.Begin();

        int result = await scanConsole.RunAsync("my library", progress, profile, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, async () =>
        {
            progress.Begin(2, 2000);
            using (progress.Enter("one.iso", 1000))
                await Task.Delay(400);
            progress.Enter("two.iso", 1000).Dispose();
            return 42;
        });

        Assert.Equal(42, result);
        string text = WithoutEscapes(output.ToString());
        Assert.Contains("Scanning my library", text);
        Assert.Contains("one.iso", text);
        Assert.Contains("2/2 (100%)", text);
    }

    [Fact]
    public async Task RunAsync_OnATerminalLetsTheScansFailureThrough()
    {
        var (console, _) = Live();
        var scanConsole = new ScanConsole(console, plain: false);

        await Assert.ThrowsAsync<InvalidDataException>(() => scanConsole.RunAsync("lib", new ScanProgress(), new ScanProfile(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            () => Task.FromException<int>(new InvalidDataException("no images"))));
    }

    [Fact]
    public void IsLive_NeedsATerminalAndNoRequestForPlainText()
    {
        Assert.False(new ScanConsole(Live().Console, plain: true).IsLive);
        Assert.False(new ScanConsole(Plain().Console, plain: false).IsLive);
        Assert.True(new ScanConsole(Live().Console, plain: false).IsLive);
    }

    private sealed class Lines : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Messages)
                Messages.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task RunAsync_WithoutATerminalLogsHowFarALongScanHasCome()
    {
        var (console, output) = Plain();
        var scanConsole = new ScanConsole(console, plain: false);
        var logger = new Lines();
        var progress = new ScanProgress();
        var profile = new ScanProfile();
        profile.Begin();

        await scanConsole.RunAsync("lib", progress, profile, logger, async () =>
        {
            progress.Begin(2, 2000);
            progress.Enter("a.iso", 1000).Dispose();
            await Task.Delay(300);
            return 0;
        }, plainInterval: TimeSpan.FromMilliseconds(40));

        Assert.Equal("", output.ToString());
        lock (logger.Messages)
        {
            Assert.NotEmpty(logger.Messages);
            Assert.All(logger.Messages, message =>
            {
                Assert.Contains("Still scanning (ISO discovery)", message);
                Assert.Contains("1 of 2 ISO images", message);
            });
        }
    }

    [Fact]
    public void WriteRun_WithoutATerminalKeepsTheTextThatScriptsRead()
    {
        var (console, output) = Plain();
        var scanConsole = new ScanConsole(console, plain: false);
        var run = Run(1, 5200, new PhaseTiming("ISO indexing", 4900, 9, 70, 1048576));

        scanConsole.WriteRun(run, 1, detailed: false, [], []);
        Assert.Equal("", output.ToString());

        scanConsole.WriteRun(run, 1, detailed: true, [], []);
        Assert.Contains("Scan 1/1: 5200 ms; 3 ISO(s)", output.ToString());
        Assert.Contains("  phase ", output.ToString());
        Assert.DoesNotContain("│", output.ToString());
    }

    [Fact]
    public void WriteRun_OnATerminalDrawsTablesAndWhatNeedsALook()
    {
        var (console, output) = Live();
        var scanConsole = new ScanConsole(console, plain: false);
        var run = Run(1, 5200, new PhaseTiming("ISO indexing", 4900, 9, 70, 1048576));

        scanConsole.WriteRun(run, 1, detailed: false, [new ExcludedSource("bad.iso", "Not an XDVDFS image")], []);
        scanConsole.WriteComparison([run, run]);

        string text = WithoutEscapes(output.ToString());
        Assert.Contains("Scanned in 5.2 s", text);
        Assert.Contains("Needs a look", text);
        Assert.Contains("bad.iso", text);
        Assert.Contains("Scans compared", text);
    }

    [Fact]
    public void MessageLog_KeepsTheLatestMessagesAndSkipsDetail()
    {
        using var log = new MessageLog();
        var logger = log.CreateLogger("scan");
        logger.LogDebug("noise");
        logger.LogTrace("more noise");
        for (int i = 0; i < 250; i++)
            logger.LogInformation("message {Number}", i);
        logger.LogError(new IOException("disk gone"), "Read failed");

        var recent = log.Recent(3);

        Assert.Equal(["message 248", "message 249", "Read failed: disk gone"], recent.Select(line => line.Text));
        Assert.Equal(LogLevel.Error, recent[^1].Level);
        Assert.DoesNotContain(log.Recent(1000), line => line.Text.Contains("noise", StringComparison.Ordinal));
        Assert.Equal(200, log.Recent(1000).Count);
    }

    [Fact]
    public void ScanPhases_AreTheOnesAScanMarksInOrder()
    {
        var profile = new ScanProfile();
        Assert.Null(profile.CurrentPhase);
        profile.Begin();
        foreach (string phase in ScanPhases.All)
        {
            Assert.Equal(phase, profile.CurrentPhase);
            profile.Mark(phase);
        }
        Assert.Null(profile.CurrentPhase);
    }
}
