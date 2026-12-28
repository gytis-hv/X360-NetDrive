using X360NetDrive.Server.Fat;
using X360NetDrive.Server.Http;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 65536);
var cacheDirectory = builder.Configuration["cache"]
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "X360-NetDrive", "server-cache");
var autoLibrary = builder.Configuration.GetValue("auto-library", false);
var includeGod = builder.Configuration.GetValue("god", false) || autoLibrary;
var godOnly = builder.Configuration.GetValue("god-only", false) || autoLibrary;
var sectorBytes = builder.Configuration.GetValue("sector-bytes", autoLibrary ? 4096 : Fat32Disk.SectorSize);
var isoMetadataLayout = builder.Configuration.GetValue("iso-metadata-layout", true);
var selectionOnly = builder.Configuration.GetValue("selection-only", false) || autoLibrary;
var app = builder.Build();
var libraryRoot = builder.Configuration["library-root"];
if (!string.IsNullOrWhiteSpace(libraryRoot) &&
    (!string.IsNullOrWhiteSpace(builder.Configuration["iso"]) ||
     !string.IsNullOrWhiteSpace(builder.Configuration["iso-root"]) ||
     !string.IsNullOrWhiteSpace(builder.Configuration["god-root"])))
    throw new ArgumentException("--library-root cannot be combined with --iso, --iso-root, or --god-root.");
using var library = await IsoLibrary.OpenAsync(builder.Configuration["iso"], libraryRoot ?? builder.Configuration["iso-root"],
    builder.Configuration["title"], includeGod, cacheDirectory, app.Logger, isoMetadataLayout: isoMetadataLayout,
    godRoot: libraryRoot ?? builder.Configuration["god-root"], selectionOnly: selectionOnly,
    godOnly: godOnly, sectorBytes: sectorBytes, autoLibrary: autoLibrary);
var snapshot = library.Snapshot;
if (builder.Configuration["control-token-file"] is { } controlTokenFile)
{
    if (!selectionOnly)
        throw new ArgumentException("Server control requires --selection-only true.");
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
var disks = library.Volumes.Select((volume, index) => new
{
    Volume = volume,
    Disk = new Fat32Disk(volume.Root, "X360NET", Convert.ToUInt32(snapshot[..8], 16) ^ (uint)index, sectorBytes),
    Path = $"/exports/{snapshot}/{(library.Volumes.Count == 1 ? "disk" : $"disk-{index + 1}")}"
}).ToArray();
var firstDisk = disks[0];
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
    Disk = firstDisk.Path, DiskBytes = firstDisk.Disk.Length, SectorBytes = firstDisk.Disk.SectorBytes,
    Disks = disks.Select(entry => new
    {
        Disk = entry.Path, DiskBytes = entry.Disk.Length, SectorBytes = entry.Disk.SectorBytes,
        entry.Volume.Games, entry.Volume.GodPackages, entry.Volume.ContentPackages
    }),
    LaunchPath = singleGame?.LaunchPath, GodPackage = singleGame?.GodPackage,
    Games = library.Games, GodPackages = library.GodPackages, ContentPackages = library.ContentPackages,
    Excluded = library.Excluded, Warnings = library.Warnings,
    IsoMetadataLayout = isoMetadataLayout,
    GodOnly = godOnly,
    AutoLibrary = autoLibrary,
    Duplicates = library.Duplicates,
    SelectionOnly = selectionOnly,
    ReadOnly = true
}));
foreach (var entry in disks)
    app.MapMethods(entry.Path, ["GET", "HEAD"], () => DiskEndpoint.Read(entry.Disk, snapshot, entry.Path));
if (selectionOnly)
{
    var selections = new Dictionary<string, Fat32Disk>(StringComparer.Ordinal);
    var selectionLock = new object();
    app.MapGet("/catalog", () => Results.Json(new
    {
        Snapshot = snapshot, Games = library.Catalog, library.GameGroups, AutoLibrary = autoLibrary,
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
        Fat32Disk disk;
        lock (selectionLock)
        {
            if (!selections.TryGetValue(selectionId, out disk!))
            {
                if (selections.Count >= 128)
                    return Results.Conflict("The server has reached its selection snapshot limit; restart it when no Xbox is using it.");
                try
                {
                    disk = new Fat32Disk(root, "X360NET", Convert.ToUInt32(selectionId[..8], 16), sectorBytes);
                }
                catch (Fat32CapacityException error)
                {
                    return Results.BadRequest(error.Message);
                }
                selections.Add(selectionId, disk);
            }
        }
        return Results.Json(new
        {
            Disk = $"/exports/{selectionId}/disk", DiskBytes = disk.Length,
            SectorBytes = disk.SectorBytes, GodOnly = godOnly, ReadOnly = true
        });
    });
    app.MapMethods("/exports/{id}/disk", ["GET", "HEAD"], (string id) =>
    {
        Fat32Disk? disk;
        lock (selectionLock)
            selections.TryGetValue(id, out disk);
        return disk is null ? Results.NotFound() : DiskEndpoint.Read(disk, id, $"/exports/{id}/disk");
    });
}
app.Logger.LogInformation("Ready: {Games} ISO(s), {GodPackages} GOD package(s), {ContentPackages} content package(s), {Excluded} excluded, {Warnings} warnings, {Volumes} virtual disk(s)",
    library.Games.Count, library.GodPackages.Count, library.ContentPackages.Count, library.Excluded.Count, library.Warnings.Count, disks.Length);
await app.RunAsync();

public partial class Program;
public sealed record SelectionRequest(string[]? Games);
