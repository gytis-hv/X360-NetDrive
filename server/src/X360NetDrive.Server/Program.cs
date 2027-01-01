using X360NetDrive.Server;
using X360NetDrive.Server.Cli;
using X360NetDrive.Server.Http;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Pis;
using X360NetDrive.Server.Storage;
using Microsoft.AspNetCore.Mvc;
using System.Diagnostics;

ServerOptions options;
try
{
    Console.WriteLine(ServerOptions.Usage);
    options = ServerOptions.Parse(args);
}
catch (ArgumentException error)
{
    Console.Error.WriteLine(error.Message);
    return 2;
}

if (options.ScanOnly)
    return await ScanOnlyAsync(options);

ServerSettings settings;
SharedKey piKey;
SharedKey webKey;
string settingsPath = Path.Combine(options.CacheDirectory, "server-settings.json");
try
{
    var loaded = await ServerSettingsStore.LoadOrCreateAsync(settingsPath);
    settings = loaded.Settings;
    piKey = SharedKey.Parse(settings.PiKey);
    webKey = SharedKey.Parse(settings.WebKey);
    Console.WriteLine($"Web UI login: {SharedKey.AdminUser} / {settings.WebKey}");
}
catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(error.Message);
    return 2;
}

// The host is given only the address to listen on; every other option was read above.
var builder = WebApplication.CreateBuilder(options.HostArguments);
// Set here and not in a settings file, because the executable is shipped on its own.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
// A host that cannot start is reported in one line where the server is run, below.
builder.Logging.AddFilter("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.None);
// Disposed last, after the library below: a scan that is being stopped still writes to the log.
await using var app = builder.Build();

// The library opens in the background: the server listens at once and reports progress on /health;
// Pis are connected when the first index of a large library has finished. Nothing is read until the
// server is known to have its address.
var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var library = new LibraryHost(async (progress, cancellation) =>
{
    await listening.Task.WaitAsync(cancellation);
    return await GameLibrary.OpenRootsAsync(options.LibraryRoots, options.CacheDirectory,
        app.Logger, progress, cancellation,
        maxConcurrency: options.ScanWorkers, logTimings: options.ScanTimings, tuning: options.ToTuning());
},
// A library of the first images done, opened again from the cache they have just been saved to. It reads nothing
// that has not been hashed and removes nothing from the cache (a scan of part of the library never does).
options.ServeWhileIndexing
    ? (done, cancellation) => GameLibrary.OpenRootsAsync(options.LibraryRoots, options.CacheDirectory,
        app.Logger, null, cancellation, maxConcurrency: options.ScanWorkers, maxIsos: done,
        tuning: options.ToTuning())
    : null, app.Logger);
_ = library.Opening.ContinueWith(opening =>
{
    if (opening.IsCompletedSuccessfully)
    {
        var volume = opening.Result.Volume;
        app.Logger.LogInformation("Ready: exposing {Games} ISO(s), {GodPackages} GOD package(s), {ContentPackages} content package(s); {Excluded} excluded, {Warnings} warnings",
            volume.Games.Length, volume.GodPackages.Length, volume.ContentPackages.Length,
            opening.Result.Excluded.Count, opening.Result.Warnings.Count);
    }
    else if (opening.IsFaulted)
    {
        app.Logger.LogCritical(opening.Exception!.GetBaseException(), "The library could not be opened.");
        app.Lifetime.StopApplication();
    }
}, TaskScheduler.Default);

// Pis are passive. This server finds them, or is told where they are, and connects to each one.
var links = new PiLinkService(library, piKey, settings.Pis, app.Logger);
var piConfiguration = new PiConfiguration(settingsPath, settings, links);
var serving = links.RunAsync(app.Lifetime.ApplicationStopping);
var page = new LibraryPage(library, webKey, links);
app.MapGet("/", page.Handle);
app.MapGet("/icon/{id}", page.Icon);
app.MapPost("/setup/pi", new PiSetupPage(webKey, () => piConfiguration.PiKey).Download)
    .WithMetadata(new RequestSizeLimitAttribute(PiSetupPage.MaximumFormBytes));
app.MapPost("/settings/pis", new PiSettingsPage(webKey, piConfiguration).Save)
    .WithMetadata(new RequestSizeLimitAttribute(PiSetupPage.MaximumFormBytes));

app.UseExceptionHandler(handler => handler.Run(async context =>
{
    var error = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    app.Logger.LogError(error, "Request failed.");
    await Results.Problem("The request could not be answered.", statusCode: 500).ExecuteAsync(context);
}));
new ExportEndpoints(library, webKey).Map(app);
try
{
    await app.StartAsync();
}
catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException)
{
    // The address given with --urls is in use, or is not one of this machine's.
    Console.Error.WriteLine($"The server could not listen for its pages: {error.Message}");
    return 1;
}
listening.SetResult();
await app.WaitForShutdownAsync();
await serving;
return library.Opening.IsFaulted ? 1 : 0;

static async Task<int> ScanOnlyAsync(ServerOptions options)
{
    // On a terminal the scan is shown live and its log messages are kept for that display; otherwise they are printed.
    var display = ScanConsole.ForProcess(options.ScanPlain);
    using var loggerFactory = LoggerFactory.Create(builder =>
    {
        if (display.IsLive)
            builder.AddProvider(display.Messages);
        else
            builder.AddSimpleConsole();
    });
    var logger = loggerFactory.CreateLogger("Scan");
    using var stopping = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        stopping.Cancel();
    };
    Console.CancelKeyPress += cancel;
    // A scan that is timed from an empty cache is repeatable; the cache it fills is of no use afterwards.
    string? temporaryCache = options.ScanFreshCache
        ? Path.Combine(Path.GetTempPath(), $"x360-scan-{Guid.NewGuid():N}") : null;
    string cache = temporaryCache ?? options.CacheDirectory;
    var runs = new List<ScanRun>();
    ReadTracer? tracer = null;
    try
    {
        if (options.ScanTraceReads is not null)
        {
            try
            {
                SourceIo.Tracer = tracer = new ReadTracer(options.ScanTraceReads, options.LibraryRoots);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"The read trace could not be written: {error.Message}");
                return 1;
            }
        }
        if (temporaryCache is not null)
            logger.LogInformation("Using the empty cache {Cache}; it is removed when the scan ends.", temporaryCache);
        for (int number = 1; number <= options.ScanRepeat; number++)
        {
            var profile = new ScanProfile { LogEachIso = options.ScanTimings };
            var progress = new ScanProgress();
            long allocated = GC.GetTotalAllocatedBytes();
            int collections = GC.CollectionCount(2);
            var timer = Stopwatch.StartNew();
            // Disposed at the end of each pass, so the next one opens every file again as a new start would.
            using var library = await display.RunAsync(string.Join("; ", options.LibraryRoots), progress, profile, logger,
                () => GameLibrary.OpenRootsAsync(options.LibraryRoots, cache,
                    logger, progress: progress, cancellationToken: stopping.Token,
                    maxConcurrency: options.ScanWorkers, maxIsos: options.ScanMaxIsos, logTimings: options.ScanTimings,
                    tuning: options.ToTuning(), profile: profile));
            timer.Stop();
            var run = new ScanRun(number, timer.Elapsed.TotalMilliseconds, library.Volume.Games.Length,
                library.Volume.GodPackages.Length, library.Volume.ContentPackages.Length, library.Excluded.Count,
                library.Warnings.Count, GC.GetTotalAllocatedBytes() - allocated, GC.CollectionCount(2) - collections,
                profile.Phases, profile.Isos, library.Snapshot);
            runs.Add(run);
            logger.LogInformation("Scan {Number}/{Runs} finished in {ElapsedMs:F0} ms: {Games} ISO(s), " +
                "{GodPackages} GOD package(s), {ContentPackages} content package(s); {Excluded} excluded, {Warnings} warnings",
                number, options.ScanRepeat, run.ElapsedMs, run.Games, run.GodPackages, run.ContentPackages,
                run.Excluded, run.Warnings);
            display.WriteRun(run, options.ScanRepeat, options.ScanTimings, library.Excluded, library.Warnings);
        }
        if (options.ScanTimings && runs.Count > 1)
            display.WriteComparison(runs);
        return 0;
    }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested)
    {
        Console.Error.WriteLine("Scan cancelled.");
        return 130;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
        or InvalidDataException)
    {
        Console.Error.WriteLine($"The library could not be opened: {error.Message}");
        return 1;
    }
    finally
    {
        Console.CancelKeyPress -= cancel;
        SourceIo.Tracer = null;
        tracer?.Dispose();
        if (options.ScanReport is not null && runs.Count > 0)
            await WriteReportAsync(options, runs, logger);
        if (temporaryCache is not null)
            TryDeleteDirectory(temporaryCache);
    }
}

static async Task WriteReportAsync(ServerOptions options, List<ScanRun> runs, ILogger logger)
{
    try
    {
        string path = Path.GetFullPath(options.ScanReport!);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, ScanReport.ToJson(options, runs));
        logger.LogInformation("Wrote the scan report to {Path}", path);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"The scan report could not be written: {error.Message}");
    }
}

static void TryDeleteDirectory(string path)
{
    try
    {
        Directory.Delete(path, recursive: true);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"The temporary cache {path} could not be removed: {error.Message}");
    }
}
