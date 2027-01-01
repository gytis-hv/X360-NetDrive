using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace X360NetDrive.Server.Library;

/// <summary>One complete scan of the library, as timed by <c>--scan-only</c>.</summary>
internal sealed record ScanRun(int Number, double ElapsedMs, int Games, int GodPackages, int ContentPackages,
    int Excluded, int Warnings, long AllocatedBytes, int Gen2Collections, IReadOnlyList<PhaseTiming> Phases,
    IReadOnlyList<IsoTiming> Isos, string Snapshot = "")
{
    public IEnumerable<IsoTiming> Indexed => Isos.Where(iso => !iso.Excluded);
    public long HashedBytes => Isos.Sum(iso => iso.HashedBytes);
    public double HashMs => Isos.Sum(iso => iso.HashMs);
}

/// <summary>Turns the timings of one or more scans into a table for the console and a JSON file.</summary>
internal static class ScanReport
{
    private const int Slowest = 8;
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string FormatRun(ScanRun run, int runs)
    {
        var text = new StringBuilder();
        text.Append(Culture, $"Scan {run.Number}/{runs}: {run.ElapsedMs:F0} ms; {run.Games} ISO(s), " +
            $"{run.GodPackages} GOD package(s), {run.ContentPackages} content package(s); " +
            $"{run.Excluded} excluded, {run.Warnings} warnings");
        if (run.Snapshot.Length > 0)
            text.Append("; snapshot ").Append(run.Snapshot);
        text.AppendLine();
        text.AppendLine(Culture, $"  {"phase",-26}{"ms",10}{"opens",8}{"reads",9}{"MB read",11}");
        foreach (var phase in run.Phases)
            text.AppendLine(Culture, $"  {phase.Name,-26}{phase.Milliseconds,10:F0}{phase.Opens,8}{phase.Reads,9}{phase.BytesRead / 1048576.0,11:F1}");
        var isos = run.Isos;
        if (isos.Count > 0)
        {
            int cached = isos.Count(iso => iso.MetadataCached);
            int excluded = isos.Count(iso => iso.Excluded);
            string Count(string index) => isos.Count(iso => iso.Index == index).ToString(Culture);
            text.AppendLine(Culture, $"  ISOs: {isos.Count - excluded} indexed, " +
                $"{excluded} excluded; metadata {cached} cached / {isos.Count - cached} read; " +
                $"hash index {Count("saved")} saved / {Count("built")} built / {Count("placeholder")} placeholder");
            if (run.HashedBytes > 0)
            {
                double indexing = run.Phases.FirstOrDefault(phase => phase.Name == ScanPhases.Indexing)?.Milliseconds ?? 0;
                text.AppendLine(Culture, $"  hashed {run.HashedBytes / 1048576.0:F0} MB in {run.HashMs:F0} ms of scanning " +
                    $"({run.HashedBytes / 1048576.0 / (run.HashMs / 1000):F1} MB/s per scan, " +
                    $"{(indexing > 0 ? run.HashedBytes / 1048576.0 / (indexing / 1000) : 0):F1} MB/s over the whole indexing phase)");
            }
            text.AppendLine(Culture, $"  waited for the hash gate {isos.Sum(iso => iso.GateWaitMs):F0} ms in all; " +
                $"allocated {run.AllocatedBytes / 1048576.0:F0} MB, {run.Gen2Collections} gen-2 collection(s)");
            text.AppendLine("  slowest ISOs:");
            foreach (var iso in isos.OrderByDescending(iso => iso.TotalMs).Take(Slowest))
                text.AppendLine(Culture, $"    {iso.TotalMs,9:F0} ms  metadata {(iso.MetadataCached ? "cached" : "read  ")} {iso.MetadataMs,6:F0}  " +
                    $"index {iso.Index,-11}{iso.IndexMs,8:F0}  {iso.SourceBytes / 1048576.0,7:F0} MB  {iso.Source}");
        }
        return text.ToString();
    }

    /// <summary>The phases of every run side by side, so a repeated scan shows what a warm cache saves.</summary>
    public static string FormatComparison(IReadOnlyList<ScanRun> runs)
    {
        var text = new StringBuilder();
        text.Append(Culture, $"{"ms",-26}");
        foreach (var run in runs)
            text.Append(Culture, $"{"scan " + run.Number,12}");
        text.AppendLine();
        foreach (string name in runs.SelectMany(run => run.Phases.Select(phase => phase.Name)).Distinct())
        {
            text.Append(Culture, $"{name,-26}");
            foreach (var run in runs)
                text.Append(Culture, $"{run.Phases.FirstOrDefault(phase => phase.Name == name)?.Milliseconds ?? 0,12:F0}");
            text.AppendLine();
        }
        text.Append(Culture, $"{"total",-26}");
        foreach (var run in runs)
            text.Append(Culture, $"{run.ElapsedMs,12:F0}");
        return text.ToString();
    }

    public static string ToJson(ServerOptions options, IReadOnlyList<ScanRun> runs) =>
        JsonSerializer.Serialize(new
        {
            Created = DateTimeOffset.Now,
            Machine = new
            {
                Environment.ProcessorCount,
                OperatingSystem = RuntimeInformation.OSDescription,
                Runtime = RuntimeInformation.FrameworkDescription
            },
            Options = new
            {
                options.LibraryRoot, options.LibraryRoots, options.ScanWorkers, options.ScanHashWorkers, options.ScanMaxIsos,
                options.ScanFilter, options.ScanSkipIsos, options.ScanNoHash, options.ScanNoGod,
                options.ScanFreshCache, options.ScanRepeat
            },
            Runs = runs
        }, JsonOptions);
}
