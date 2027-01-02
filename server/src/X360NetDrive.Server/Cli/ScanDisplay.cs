using System.Globalization;
using Spectre.Console;
using Spectre.Console.Rendering;
using X360NetDrive.Server.Library;

namespace X360NetDrive.Server.Cli;

/// <summary>
/// What a scan looks like on a terminal: a live panel while the library opens, and tables once it has.
/// Everything here only builds Spectre renderables from data, so it can be rendered to any console and tested.
/// </summary>
internal static class ScanDisplay
{
    private const int BarWidth = 28;
    private const int ShownActivities = 8;
    private const int ShownMessages = 4;
    private const int ShownProblems = 15;
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    /// <summary>The live panel: how far the scan has come, what it is reading now, and the latest messages.</summary>
    public static IRenderable Live(string library, ScanProgressSnapshot progress, ScanProfile profile,
        IReadOnlyList<LogLine> messages, int width, bool unicode)
    {
        var rows = new List<IRenderable> { Overall(progress, profile, unicode) };
        var active = progress.Active
            .OrderBy(activity => activity.State == ScanActivityState.Hashing ? 0 : activity.State == ScanActivityState.Queued ? 1 : 2)
            .ThenBy(activity => activity.Source, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (active.Length > 0)
        {
            rows.Add(new Rule("[grey]in progress[/]") { Justification = Justify.Left });
            rows.Add(Activities(active, width, unicode));
        }
        var recent = messages.TakeLast(ShownMessages).ToArray();
        if (recent.Length > 0)
        {
            rows.Add(new Rule("[grey]messages[/]") { Justification = Justify.Left });
            rows.Add(new Rows(recent.Select(line => new Markup(Message(line, Math.Max(30, width - 8))))));
        }
        return new Panel(new Rows(rows))
        {
            Header = new PanelHeader($" Scanning {Markup.Escape(Shorten(library, Math.Max(20, width - 20)))} "),
            Border = BoxBorder.Rounded,
            Padding = new Padding(1, 0)
        };
    }

    private static IRenderable Overall(ScanProgressSnapshot progress, ScanProfile profile, bool unicode)
    {
        var grid = new Grid().AddColumn(new GridColumn().NoWrap()).AddColumn();
        double images = progress.Total == 0 ? 0 : (double)progress.Done / progress.Total;
        grid.AddRow("[grey]ISO images[/]",
            $"{Bar(images, unicode, "green")} {progress.Done.ToString(Culture)}/{progress.Total.ToString(Culture)} ({images.ToString("0%", Culture)})");
        if (progress.TotalBytes > 0)
        {
            double bytes = (double)progress.DoneBytes / progress.TotalBytes;
            grid.AddRow("[grey]Data[/]",
                $"{Bar(bytes, unicode, "blue")} {ScanText.Bytes(progress.DoneBytes)} of {ScanText.Bytes(progress.TotalBytes)} ({bytes.ToString("0%", Culture)})");
        }
        grid.AddRow("[grey]Hash indexes[/]", Hashing(progress));
        string phase = profile.CurrentPhase is { } current
            ? $"{Markup.Escape(current)} ({ScanPhases.All.ToList().IndexOf(current) + 1} of {ScanPhases.All.Count}), {ScanText.Duration(profile.CurrentPhaseElapsed)}"
            : "starting";
        grid.AddRow("[grey]Phase[/]", phase);
        string time = $"elapsed {ScanText.Duration(progress.Elapsed)}";
        if (progress.Eta is { } eta && progress.Done < progress.Total)
            time += $", about [bold]{ScanText.Duration(eta)}[/] left [grey](estimate)[/]";
        grid.AddRow("[grey]Time[/]", time);
        return grid;
    }

    private static string Hashing(ScanProgressSnapshot progress)
    {
        if (!progress.IsHashing)
            return "[grey]none needed so far: saved indexes are used[/]";
        string text = $"{ScanText.Bytes(progress.HashedBytes)} of about {ScanText.Bytes(progress.HashBytesExpected)} read";
        if (progress.HashBytesPerSecond is > 0 and var rate)
            text += $" at [bold]{ScanText.Bytes((long)rate)}/s[/]";
        return text;
    }

    private static IRenderable Activities(IReadOnlyList<ScanActivity> active, int width, bool unicode)
    {
        var table = new Table().Border(TableBorder.None).HideHeaders().NoSafeBorder();
        table.AddColumn(new TableColumn("state").NoWrap());
        table.AddColumn(new TableColumn("source"));
        table.AddColumn(new TableColumn("progress").NoWrap());
        int name = Math.Max(20, width - BarWidth - 30);
        foreach (var activity in active.Take(ShownActivities))
        {
            string state = activity.State switch
            {
                ScanActivityState.Hashing => "[green]hashing[/]",
                ScanActivityState.Queued => "[yellow]queued[/]",
                _ => "[grey]opening[/]"
            };
            string progress = activity.State switch
            {
                ScanActivityState.Hashing when activity.HashBytes > 0 =>
                    $"{Bar((double)activity.HashedBytes / activity.HashBytes, unicode, "green", 12)} {ScanText.Bytes(activity.HashedBytes)}/{ScanText.Bytes(activity.HashBytes)}",
                _ => $"[grey]{ScanText.Bytes(activity.SourceBytes)}[/]"
            };
            table.AddRow(state, Markup.Escape(Shorten(activity.Source, name)), progress);
        }
        if (active.Count > ShownActivities)
            table.AddRow("", $"[grey]and {active.Count - ShownActivities} more[/]", "");
        return table;
    }

    private static string Message(LogLine line, int width)
    {
        string color = line.Level >= LogLevel.Error ? "red" : line.Level == LogLevel.Warning ? "yellow" : "grey";
        return $"[{color}]{Markup.Escape(Shorten(line.Text.ReplaceLineEndings(" "), width))}[/]";
    }

    /// <summary>A bar of <paramref name="width"/> cells, <paramref name="fraction"/> filled; text characters on terminals without Unicode.</summary>
    internal static string Bar(double fraction, bool unicode, string color, int width = BarWidth)
    {
        int filled = (int)Math.Round(Math.Clamp(double.IsNaN(fraction) ? 0 : fraction, 0, 1) * width);
        char on = unicode ? '█' : '#';
        char off = unicode ? '░' : '-';
        return $"[{color}]{new string(on, filled)}[/][grey]{new string(off, width - filled)}[/]";
    }

    /// <summary>Cuts the end off a long sentence.</summary>
    internal static string Truncate(string text, int max) =>
        text.Length <= max || max < 2 ? text : text[..(max - 1)] + "…";

    /// <summary>Cuts the middle out of a long text so both ends (a folder and a file name) stay readable.</summary>
    internal static string Shorten(string text, int max)
    {
        if (text.Length <= max || max < 8)
            return text;
        int head = (max - 1) / 2;
        int tail = max - 1 - head;
        return text[..head] + "…" + text[^tail..];
    }

    /// <summary>The outcome of one scan: what it found, where the time went, and with <paramref name="detailed"/> which ISOs were slowest.</summary>
    public static IRenderable Summary(ScanRun run, int runs, bool detailed, bool unicode)
    {
        var rows = new List<IRenderable>();
        var found = new Grid().AddColumn(new GridColumn().NoWrap()).AddColumn();
        found.AddRow("[grey]Found[/]", $"[bold]{run.Games}[/] ISO game(s), [bold]{run.GodPackages}[/] GOD package(s), [bold]{run.ContentPackages}[/] content package(s)");
        found.AddRow("[grey]Left out[/]",
            $"{Count(run.Excluded, "excluded", "yellow")}, {Count(run.Warnings, "warning(s)", "yellow")}");
        if (run.Isos.Count > 0)
            found.AddRow("[grey]Indexes[/]", Indexes(run));
        found.AddRow("[grey]Memory[/]", $"{run.AllocatedBytes / 1048576.0:F0} MB allocated, {run.Gen2Collections} gen-2 collection(s)");
        rows.Add(found);

        rows.Add(new Rule("[grey]phases[/]") { Justification = Justify.Left });
        var phases = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
        phases.AddColumn("phase");
        phases.AddColumn(new TableColumn("time").RightAligned());
        phases.AddColumn(new TableColumn("share").NoWrap());
        phases.AddColumn(new TableColumn("opens").RightAligned());
        phases.AddColumn(new TableColumn("reads").RightAligned());
        phases.AddColumn(new TableColumn("MB read").RightAligned());
        double total = Math.Max(1, run.Phases.Sum(phase => phase.Milliseconds));
        double longest = run.Phases.Count == 0 ? 0 : run.Phases.Max(phase => phase.Milliseconds);
        foreach (var phase in run.Phases)
        {
            string color = phase.Milliseconds == longest && longest > 0 ? "yellow" : "green";
            phases.AddRow(Markup.Escape(phase.Name), Time(phase.Milliseconds),
                Bar(phase.Milliseconds / total, unicode, color, 12), phase.Opens.ToString(Culture),
                phase.Reads.ToString(Culture), (phase.BytesRead / 1048576.0).ToString("F1", Culture));
        }
        rows.Add(phases);

        if (detailed && run.Isos.Count > 0)
        {
            rows.Add(new Rule("[grey]slowest ISOs[/]") { Justification = Justify.Left });
            var slowest = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
            slowest.AddColumn(new TableColumn("total").RightAligned());
            slowest.AddColumn(new TableColumn("metadata").RightAligned());
            slowest.AddColumn("");
            slowest.AddColumn(new TableColumn("index").RightAligned());
            slowest.AddColumn("");
            slowest.AddColumn(new TableColumn("size").RightAligned());
            slowest.AddColumn("ISO");
            foreach (var iso in run.Isos.OrderByDescending(iso => iso.TotalMs).Take(8))
                slowest.AddRow(Time(iso.TotalMs), Time(iso.MetadataMs), iso.MetadataCached ? "[green]cached[/]" : "[yellow]read[/]",
                    Time(iso.IndexMs), iso.Index == "built" ? "[yellow]built[/]" : $"[grey]{iso.Index}[/]",
                    ScanText.Bytes(iso.SourceBytes), Markup.Escape(iso.Source));
            rows.Add(slowest);
        }
        return new Panel(new Rows(rows))
        {
            Header = new PanelHeader(runs > 1
                ? $" Scan {run.Number}/{runs}: {ScanText.Duration(TimeSpan.FromMilliseconds(run.ElapsedMs))} "
                : $" Scanned in {ScanText.Duration(TimeSpan.FromMilliseconds(run.ElapsedMs))} "),
            Border = BoxBorder.Rounded,
            Padding = new Padding(1, 0)
        };
    }

    private static string Indexes(ScanRun run)
    {
        var isos = run.Isos;
        int cached = isos.Count(iso => iso.MetadataCached);
        int Count(string index) => isos.Count(iso => iso.Index == index);
        string text = $"metadata {cached} cached / {isos.Count - cached} read; hash index {Count("saved")} saved / [bold]{Count("built")} built[/]";
        if (Count("placeholder") > 0)
            text += $" / {Count("placeholder")} placeholder";
        if (run.HashedBytes > 0 && run.HashMs > 0)
            text += $"; hashed {ScanText.Bytes(run.HashedBytes)} at {ScanText.Bytes((long)(run.HashedBytes / (run.HashMs / 1000)))}/s per scan";
        return text;
    }

    /// <summary>The phases of every scan side by side, with how much faster the last one was than the first.</summary>
    public static IRenderable Comparison(IReadOnlyList<ScanRun> runs)
    {
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey).Title("Scans compared");
        table.AddColumn("phase");
        foreach (var run in runs)
            table.AddColumn(new TableColumn($"scan {run.Number}").RightAligned());
        if (runs.Count > 1)
            table.AddColumn(new TableColumn("last vs first").RightAligned());
        foreach (string name in runs.SelectMany(run => run.Phases.Select(phase => phase.Name)).Distinct())
        {
            double[] times = [.. runs.Select(run => run.Phases.FirstOrDefault(phase => phase.Name == name)?.Milliseconds ?? 0)];
            var cells = new List<string> { Markup.Escape(name) };
            cells.AddRange(times.Select(Time));
            if (runs.Count > 1)
                cells.Add(Ratio(times[0], times[^1]));
            table.AddRow([.. cells]);
        }
        var totals = new List<string> { "[bold]total[/]" };
        totals.AddRange(runs.Select(run => $"[bold]{Time(run.ElapsedMs)}[/]"));
        if (runs.Count > 1)
            totals.Add(Ratio(runs[0].ElapsedMs, runs[^1].ElapsedMs));
        table.AddRow([.. totals]);
        return table;
    }

    /// <summary>What was excluded and what drew a warning, so a long scan's problems are not left in its scroll-back.</summary>
    public static IRenderable? Problems(IReadOnlyList<ExcludedSource> excluded, IReadOnlyList<LibraryWarning> warnings, int width)
    {
        if (excluded.Count == 0 && warnings.Count == 0)
            return null;
        int reason = Math.Max(30, width - 50);
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey).Title("Needs a look");
        table.AddColumn("");
        table.AddColumn("source");
        table.AddColumn("why");
        foreach (var item in excluded.Take(ShownProblems))
            table.AddRow("[red]excluded[/]", Markup.Escape(Shorten(item.Source, 40)), Markup.Escape(Truncate(item.Reason, reason)));
        foreach (var item in warnings.Take(Math.Max(0, ShownProblems - excluded.Count)))
            table.AddRow("[yellow]warning[/]", Markup.Escape(Shorten(item.Source, 40)), Markup.Escape(Truncate(item.Reason, reason)));
        int more = excluded.Count + warnings.Count - ShownProblems;
        if (more > 0)
            table.Caption($"and {more} more; the JSON report and /manifest list all of them");
        return table;
    }

    private static string Count(int count, string what, string color) =>
        count == 0 ? $"[grey]0 {what}[/]" : $"[{color}]{count} {what}[/]";

    private static string Time(double milliseconds) =>
        milliseconds < 1000 ? $"{milliseconds:F0} ms" : ScanText.Duration(TimeSpan.FromMilliseconds(milliseconds));

    private static string Ratio(double first, double last) =>
        first <= 0 || last <= 0 ? "" : last <= first ? $"[green]{first / last:F1}x faster[/]" : $"[red]{last / first:F1}x slower[/]";
}
