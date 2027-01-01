using Spectre.Console;
using Spectre.Console.Rendering;
using X360NetDrive.Server.Library;

namespace X360NetDrive.Server.Cli;

/// <summary>
/// Shows a scan to the person who ran <c>--scan-only</c>. On a terminal it is a live display that follows the
/// scan, then tables; anywhere else (output redirected, a CI job, <c>--scan-plain</c>) nothing is drawn, a
/// progress line is logged now and then, and reports stay plain text that scripts can read.
/// </summary>
internal sealed class ScanConsole
{
    /// <summary>How often a plain console is told how far a long scan has come.</summary>
    internal static readonly TimeSpan PlainInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Refresh = TimeSpan.FromMilliseconds(150);

    private readonly IAnsiConsole console;

    public ScanConsole(IAnsiConsole console, bool plain)
    {
        this.console = console;
        IsLive = !plain && console.Profile.Capabilities.Interactive && console.Profile.Out.IsTerminal;
    }

    /// <summary>The console of this process, with what Spectre finds out about the terminal.</summary>
    public static ScanConsole ForProcess(bool plain) => new(AnsiConsole.Console, plain);

    /// <summary>Whether the display is drawn live. Then log messages are kept for it (<see cref="Messages"/>) and not printed.</summary>
    public bool IsLive { get; }

    public MessageLog Messages { get; } = new();

    /// <summary>Runs <paramref name="scan"/>, showing <paramref name="progress"/> while it does.</summary>
    public async Task<T> RunAsync<T>(string library, ScanProgress progress, ScanProfile profile, ILogger logger,
        Func<Task<T>> scan, TimeSpan? plainInterval = null)
    {
        if (!IsLive)
            return await RunPlainAsync(progress, profile, logger, scan, plainInterval ?? PlainInterval);
        T result = default!;
        await console.Live(Frame(library, progress, profile)).AutoClear(false).StartAsync(async context =>
        {
            var task = scan();
            while (!task.IsCompleted)
            {
                context.UpdateTarget(Frame(library, progress, profile));
                await Task.WhenAny(task, Task.Delay(Refresh));
            }
            result = await task;
            context.UpdateTarget(Frame(library, progress, profile));
        });
        return result;
    }

    private IRenderable Frame(string library, ScanProgress progress, ScanProfile profile) =>
        ScanDisplay.Live(library, progress.Snapshot(), profile, Messages.Recent(10), console.Profile.Width,
            console.Profile.Capabilities.Unicode);

    private static async Task<T> RunPlainAsync<T>(ScanProgress progress, ScanProfile profile, ILogger logger,
        Func<Task<T>> scan, TimeSpan interval)
    {
        var task = scan();
        while (!task.IsCompleted)
        {
            await Task.WhenAny(task, Task.Delay(interval));
            var snapshot = progress.Snapshot();
            if (!task.IsCompleted && snapshot.Total > 0)
                logger.LogInformation("Still scanning ({Phase}): {Progress}", profile.CurrentPhase ?? "starting",
                    ScanText.Describe(snapshot));
        }
        return await task;
    }

    /// <summary>Writes what one scan found and cost. Plain text when not live, or when <paramref name="detailed"/> is asked for plainly.</summary>
    public void WriteRun(ScanRun run, int runs, bool detailed, IReadOnlyList<ExcludedSource> excluded,
        IReadOnlyList<LibraryWarning> warnings)
    {
        if (!IsLive)
        {
            if (detailed)
                console.Profile.Out.Writer.WriteLine(ScanReport.FormatRun(run, runs));
            return;
        }
        console.Write(ScanDisplay.Summary(run, runs, detailed, console.Profile.Capabilities.Unicode));
        if (ScanDisplay.Problems(excluded, warnings, console.Profile.Width) is { } problems)
            console.Write(problems);
    }

    /// <summary>Writes the phases of every scan side by side; only worth it for more than one.</summary>
    public void WriteComparison(IReadOnlyList<ScanRun> runs)
    {
        if (IsLive)
            console.Write(ScanDisplay.Comparison(runs));
        else
            console.Profile.Out.Writer.WriteLine(ScanReport.FormatComparison(runs));
    }
}
