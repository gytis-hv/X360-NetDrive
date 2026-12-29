using X360NetDrive.Server.Fat;
using X360NetDrive.Server.Http;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 65536);
foreach (var option in new[] { "god", "god-only", "selection-only", "iso-metadata-layout", "auto-library" })
{
    if (builder.Configuration[option] is not null)
        throw new ArgumentException($"--{option} is no longer supported; the server always uses the automatic GOD library.");
}
if (builder.Configuration["sector-bytes"] is not null)
    throw new ArgumentException("--sector-bytes is no longer supported; the server always uses 4096-byte sectors.");
var cacheDirectory = builder.Configuration["cache"]
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "X360-NetDrive", "server-cache");
var app = builder.Build();
var libraryRoot = builder.Configuration["library-root"];
if (!string.IsNullOrWhiteSpace(libraryRoot) &&
    (!string.IsNullOrWhiteSpace(builder.Configuration["iso"]) ||
     !string.IsNullOrWhiteSpace(builder.Configuration["iso-root"]) ||
     !string.IsNullOrWhiteSpace(builder.Configuration["god-root"])))
    throw new ArgumentException("--library-root cannot be combined with --iso, --iso-root, or --god-root.");
using var library = await IsoLibrary.OpenAsync(builder.Configuration["iso"], libraryRoot ?? builder.Configuration["iso-root"],
    builder.Configuration["title"], cacheDirectory, app.Logger,
    godRoot: libraryRoot ?? builder.Configuration["god-root"]);
var snapshot = library.Snapshot;
if (builder.Configuration["control-token-file"] is { } controlTokenFile)
{
    var publicUrl = builder.Configuration["public-url"]
        ?? throw new ArgumentException("Server control requires --public-url reachable by the Pi.");
    var piUrl = builder.Configuration["pi-url"];
    var token = (await File.ReadAllTextAsync(controlTokenFile)).Trim();
    var statePath = builder.Configuration["selection-state"]
        ?? Path.Combine(cacheDirectory, "selected-games.json");
    var control = new ServerControl(library, piUrl, publicUrl, token, statePath);
    app.MapMethods("/control", ["GET", "POST"], control.Handle);
    app.MapGet("/control/icon/{id}", control.Icon);
}
var volume = library.Volume;
var disk = new Fat32Disk(volume.Root, "X360NET", Convert.ToUInt32(snapshot[..8], 16));
var diskPath = $"/exports/{snapshot}/disk";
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
    Disk = diskPath, DiskBytes = disk.Length, SectorBytes = disk.SectorBytes,
    Disks = new[] { new
    {
        Disk = diskPath, DiskBytes = disk.Length, SectorBytes = disk.SectorBytes,
        volume.Games, volume.GodPackages, volume.ContentPackages
    } },
    LaunchPath = singleGame?.LaunchPath, GodPackage = singleGame?.GodPackage,
    Games = library.Games, GodPackages = library.GodPackages, ContentPackages = library.ContentPackages,
    Excluded = library.Excluded, Warnings = library.Warnings,
    IsoMetadataLayout = true,
    GodOnly = true,
    AutoLibrary = true,
    Duplicates = library.Duplicates,
    SelectionOnly = true,
    ReadOnly = true
}));
app.MapMethods(diskPath, ["GET", "HEAD"], () => DiskEndpoint.Read(disk, snapshot, diskPath));
var selections = new Dictionary<string, Fat32Disk>(StringComparer.Ordinal);
var selectionLock = new object();
app.MapGet("/catalog", () => Results.Json(new
{
    Snapshot = snapshot, Games = library.Catalog, library.GameGroups, AutoLibrary = true,
    DefaultGames = library.ResolveSelection([]), library.Duplicates
}));
app.MapPost("/selections", (SelectionRequest request) =>
{
    if (request.Games is null)
        return Results.BadRequest("Supply a list of game identifiers.");
    var ids = request.Games.Order(StringComparer.Ordinal).ToArray();
    VirtualDirectory root;
    try
    {
        root = library.ProjectSelection(ids);
    }
    catch (ArgumentException error)
    {
        return Results.BadRequest(error.Message);
    }
    string selectionId = Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { snapshot, ids })))).ToLowerInvariant()[..24];
    Fat32Disk selectedDisk;
    lock (selectionLock)
    {
        if (!selections.TryGetValue(selectionId, out selectedDisk!))
        {
            if (selections.Count >= 128)
                return Results.Conflict("The server has reached its selection snapshot limit; restart it when no Xbox is using it.");
            try
            {
                selectedDisk = new Fat32Disk(root, "X360NET", Convert.ToUInt32(selectionId[..8], 16));
            }
            catch (Fat32CapacityException error)
            {
                return Results.BadRequest(error.Message);
            }
            selections.Add(selectionId, selectedDisk);
        }
    }
    return Results.Json(new
    {
        Disk = $"/exports/{selectionId}/disk", DiskBytes = selectedDisk.Length,
        SectorBytes = selectedDisk.SectorBytes, GodOnly = true, ReadOnly = true
    });
});
app.MapMethods("/exports/{id}/disk", ["GET", "HEAD"], (string id) =>
{
    Fat32Disk? selectedDisk;
    lock (selectionLock)
        selections.TryGetValue(id, out selectedDisk);
    return selectedDisk is null ? Results.NotFound() : DiskEndpoint.Read(selectedDisk, id, $"/exports/{id}/disk");
});
app.Logger.LogInformation("Ready: {Games} ISO(s), {GodPackages} GOD package(s), {ContentPackages} content package(s), {Excluded} excluded, {Warnings} warnings",
    library.Games.Count, library.GodPackages.Count, library.ContentPackages.Count, library.Excluded.Count, library.Warnings.Count);
await app.RunAsync();

public partial class Program;
public sealed record SelectionRequest(string[]? Games);
