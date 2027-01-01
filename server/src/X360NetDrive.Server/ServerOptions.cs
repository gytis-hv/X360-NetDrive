using Microsoft.AspNetCore.Http;
using System.Globalization;
using X360NetDrive.Server.Library;

namespace X360NetDrive.Server;

/// <summary>
/// What the command line asks for. The current directory is the default library root; persistent
/// settings hold only the server's generated keys.
/// </summary>
internal sealed record ServerOptions(string LibraryRoot,
    string CacheDirectory, string[] HostArguments, bool ScanOnly, int ScanWorkers,
    int? ScanMaxIsos, bool ScanTimings, string? ScanFilter = null, int ScanSkipIsos = 0, int ScanRepeat = 1,
    bool ScanNoHash = false, bool ScanNoGod = false, int ScanHashWorkers = 1, string? ScanReport = null,
    bool ScanFreshCache = false, string? ScanTraceReads = null, bool ScanPlain = false,
    bool ServeWhileIndexing = false, bool ScanSingleHashGate = false, bool ScanCachedReads = false, IReadOnlyList<string>? MoreLibraryRoots = null)
{
    /// <summary>Every <c>--library-root</c>, the first being <see cref="LibraryRoot"/>.</summary>
    public IReadOnlyList<string> LibraryRoots => [LibraryRoot, .. MoreLibraryRoots ?? []];

    public const string Usage =
        "Options: [--library-root <directory>]; if omitted, the current working directory is scanned; " +
        "give it more than once for a library spread over several folders or disks, which are hashed at the same time; " +
        "[--cache <directory>]; [--urls <address>]; [--scan-workers <1-64>]; [--scan-hash-workers <1-16>]; " +
        "[--scan-timings]; [--serve-while-indexing] let Pis use the images indexed so far while a first scan goes on; [--scan-only].\n" +
        "With --scan-only the library is scanned and the server is not started. To work on the scan: " +
        "[--scan-filter <text>] only ISOs whose path contains the text; [--scan-skip-isos <count>]; " +
        "[--scan-max-isos <count>]; [--scan-repeat <1-100>] scan again in the same process; " +
        "[--scan-no-hash] build no hash indexes; [--scan-no-god] leave out GOD packages and loose content; " +
        "[--scan-fresh-cache] use an empty temporary cache; [--scan-report <file>] write the timings as JSON; " +
        "[--scan-trace-reads <file>] write every read under 1 MiB (when, how long, where) as tab-separated text; " +
        "[--scan-cached-reads] read images through the file cache to hash them, as a scan once did (applies to the server as well); " +
        "[--scan-single-hash-gate] hash one image at a time across all disks, as before images on different disks overlapped; " +
        "[--scan-plain] plain text and log lines even on a terminal (the live display is used only on a terminal).";

    private static readonly string[] Names =
    [
        "library-root", "cache", "urls", "scan-only", "scan-workers", "scan-timings", "scan-hash-workers", "serve-while-indexing", "scan-cached-reads",
        "scan-max-isos", "scan-filter", "scan-skip-isos", "scan-repeat", "scan-no-hash", "scan-no-god",
        "scan-fresh-cache", "scan-report", "scan-trace-reads", "scan-plain", "scan-single-hash-gate"
    ];
    private static readonly string[] Flags =
        ["scan-only", "scan-timings", "scan-no-hash", "scan-no-god", "scan-fresh-cache", "scan-plain", "serve-while-indexing",
         "scan-single-hash-gate", "scan-cached-reads"];

    /// <summary>Options that work on the scan itself and so have no meaning for a server that is started.</summary>
    private static readonly string[] ScanOnlyNames =
    [
        "scan-max-isos", "scan-filter", "scan-skip-isos", "scan-repeat", "scan-no-hash", "scan-no-god",
        "scan-fresh-cache", "scan-report", "scan-trace-reads", "scan-plain", "scan-single-hash-gate"
    ];

    public static ServerOptions Parse(string[] args)
    {
        var given = Read(args, out var roots);
        string? Value(string name) => given.GetValueOrDefault(name);

        string libraryRoot = Value("library-root") ?? Environment.CurrentDirectory;
        if (roots.Count > 1)
            RootLabels.Prepare(roots); // refuses the same folder twice and one inside another
        string cache = Value("cache") ?? Path.Combine(Environment.CurrentDirectory, ".cache");
        bool scanOnly = given.ContainsKey("scan-only");
        int workers = Number("scan-workers", 1, 64) ?? IsoImageIndexer.DefaultConcurrency;
        int? maxIsos = Number("scan-max-isos", 0, int.MaxValue);
        int skipIsos = Number("scan-skip-isos", 0, int.MaxValue) ?? 0;
        int repeat = Number("scan-repeat", 1, 100) ?? 1;
        int hashWorkers = Number("scan-hash-workers", 1, ScanTuning.MaxHashWorkers) ?? 1;
        if (!scanOnly)
            foreach (string name in ScanOnlyNames)
                if (given.ContainsKey(name))
                    throw new ArgumentException($"--{name} requires --scan-only.");
        if (scanOnly && Value("urls") is not null)
            throw new ArgumentException("--urls cannot be used with --scan-only.");
        if (scanOnly && given.ContainsKey("serve-while-indexing"))
            throw new ArgumentException("--serve-while-indexing cannot be used with --scan-only.");
        if (given.ContainsKey("scan-fresh-cache") && given.ContainsKey("cache"))
            throw new ArgumentException("--scan-fresh-cache cannot be used with --cache.");
        return new ServerOptions(libraryRoot, cache,
            Value("urls") is { } urls ? ["--urls", CheckUrls(urls)] : [],
            scanOnly, workers, maxIsos, given.ContainsKey("scan-timings"), Value("scan-filter"), skipIsos, repeat,
            given.ContainsKey("scan-no-hash"), given.ContainsKey("scan-no-god"), hashWorkers, Value("scan-report"),
            given.ContainsKey("scan-fresh-cache"), Value("scan-trace-reads"), given.ContainsKey("scan-plain"),
            given.ContainsKey("serve-while-indexing"), given.ContainsKey("scan-single-hash-gate"),
            given.ContainsKey("scan-cached-reads"), roots.Count > 1 ? roots.Skip(1).ToArray() : null);

        int? Number(string name, int min, int max)
        {
            string? value = Value(name);
            if (value is null)
                return null;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int result) ||
                result < min || result > max)
                throw new ArgumentException($"--{name} must be an integer from {min} to {max}.");
            return result;
        }
    }

    /// <summary>The scan settings that are not the number of ISOs read at once.</summary>
    public ScanTuning ToTuning() => new()
    {
        HashWorkers = ScanHashWorkers,
        IsoFilter = ScanFilter,
        SkipIsos = ScanSkipIsos,
        SkipHashing = ScanNoHash,
        SkipGodRoot = ScanNoGod,
        CachedReads = ScanCachedReads,
        DriveOf = ScanSingleHashGate ? _ => "all disks" : null
    };

    /// <summary>
    /// The pages are served over plain HTTP: nothing on the command line could give the server a
    /// certificate, so an https address would only fail later, while the server starts.
    /// </summary>
    private static string CheckUrls(string urls)
    {
        foreach (string url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (BindingAddress.Parse(url) is { Scheme: "http", IsUnixPipe: false, IsNamedPipe: false })
                    continue;
            }
            catch (FormatException)
            {
            }
            throw new ArgumentException($"--urls: '{url}' is not an address such as http://192.168.1.50:8081.");
        }
        return urls;
    }

    /// <summary>
    /// Reads <c>--name value</c> and <c>--name=value</c> pairs, refusing anything else. A value that
    /// itself begins with <c>--</c> has to be written in the second form, so an option whose value was
    /// forgotten is reported instead of swallowing the option after it.
    /// </summary>
    private static Dictionary<string, string> Read(string[] args, out List<string> libraryRoots)
    {
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        libraryRoots = [];
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Unexpected argument '{args[i]}'. {Usage}");
            string name = args[i][2..];
            string? value = null;
            int equals = name.IndexOf('=');
            if (equals >= 0)
                (name, value) = (name[..equals], name[(equals + 1)..]);
            if (!Names.Contains(name, StringComparer.Ordinal))
                throw new ArgumentException($"Unknown option --{name}. {Usage}");
            if (Flags.Contains(name, StringComparer.Ordinal))
            {
                if (equals >= 0)
                    throw new ArgumentException($"--{name} does not take a value.");
                if (!given.TryAdd(name, "true"))
                    throw new ArgumentException($"--{name} was given more than once.");
                continue;
            }
            if (equals < 0 && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                value = args[++i];
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"--{name} needs a value.");
            if (name == "library-root")
                libraryRoots.Add(value);
            if (!given.TryAdd(name, value) && name != "library-root")
                throw new ArgumentException($"--{name} was given more than once.");
        }
        return given;
    }

}
