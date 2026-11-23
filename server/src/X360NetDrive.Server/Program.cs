using X360NetDrive.Server.Fat;
using X360NetDrive.Server.Http;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 65536);
var cacheDirectory = builder.Configuration["cache"]
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "X360-NetDrive", "server-cache");
var includeGod = builder.Configuration.GetValue("god", false);
var isoMetadataLayout = builder.Configuration.GetValue("iso-metadata-layout", true);
var app = builder.Build();
var libraryRoot = builder.Configuration["library-root"];
if (!string.IsNullOrWhiteSpace(libraryRoot) &&
    (!string.IsNullOrWhiteSpace(builder.Configuration["iso"]) ||
     !string.IsNullOrWhiteSpace(builder.Configuration["iso-root"]) ||
     !string.IsNullOrWhiteSpace(builder.Configuration["god-root"])))
    throw new ArgumentException("--library-root cannot be combined with --iso, --iso-root, or --god-root.");
using var library = await IsoLibrary.OpenAsync(builder.Configuration["iso"], libraryRoot ?? builder.Configuration["iso-root"],
    builder.Configuration["title"], includeGod, cacheDirectory, app.Logger, isoMetadataLayout: isoMetadataLayout,
    godRoot: libraryRoot ?? builder.Configuration["god-root"]);
var root = library.Root;
var snapshot = library.Snapshot;
var disk = new Fat32Disk(root, "X360NET", Convert.ToUInt32(snapshot[..8], 16));
var exportPath = $"/exports/{snapshot}/disk";
var singleGame = library.Games.Count == 1 ? library.Games[0] : null;
app.UseExceptionHandler(handler => handler.Run(async context =>
{
    var error = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    app.Logger.LogError(error, "Virtual export request failed.");
    await Results.Problem("Virtual export read failed.", statusCode: 500).ExecuteAsync(context);
}));
app.MapGet("/health", () => Results.Ok(new
{
    Status = "ready", TitleId = singleGame?.TitleId, Games = library.Games.Count,
    GodPackages = library.GodPackages.Count, ContentPackages = library.ContentPackages.Count,
    Excluded = library.Excluded.Count, Warnings = library.Warnings.Count
}));
app.MapGet("/", () => Results.Json(new
{
    Title = singleGame?.Title ?? (library.Games.Count == 0 ? "GOD library" : "ISO library"),
    TitleId = singleGame?.TitleId, MediaId = singleGame?.MediaId,
    Disk = exportPath, DiskBytes = disk.Length, SectorBytes = Fat32Disk.SectorSize,
    LaunchPath = singleGame?.LaunchPath, GodPackage = singleGame?.GodPackage,
    Games = library.Games, GodPackages = library.GodPackages, ContentPackages = library.ContentPackages,
    Excluded = library.Excluded, Warnings = library.Warnings,
    IsoMetadataLayout = isoMetadataLayout,
    ReadOnly = true
}));
app.MapMethods(exportPath, ["GET", "HEAD"], () => DiskEndpoint.Read(disk, snapshot, exportPath));
app.Logger.LogInformation("Ready: {Games} ISO(s), {GodPackages} GOD package(s), {ContentPackages} content package(s), {Excluded} excluded, {Warnings} warnings, virtual disk {Bytes} bytes at {DiskPath}",
    library.Games.Count, library.GodPackages.Count, library.ContentPackages.Count, library.Excluded.Count, library.Warnings.Count, disk.Length, exportPath);
await app.RunAsync();

public partial class Program;
