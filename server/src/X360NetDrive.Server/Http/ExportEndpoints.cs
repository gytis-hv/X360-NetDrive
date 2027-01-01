using X360NetDrive.Server.Library;
using X360NetDrive.Server.Pis;

namespace X360NetDrive.Server.Http;

/// <summary>
/// What this server exposes, for people and scripts. The disk itself is not served over HTTP.
/// <c>/health</c> gives counts to anyone; <c>/manifest</c> names every source, so it requires the web UI key when configured.
/// </summary>
internal sealed class ExportEndpoints(LibraryHost host, SharedKey? webKey)
{
    public void Map(WebApplication app)
    {
        app.MapGet("/health", Health);
        app.MapGet("/manifest", Manifest);
    }

    private IResult Health(HttpResponse response)
    {
        var progress = host.Progress.Snapshot();
        if (host.Library is not { } library)
            return Indexing(response, new HealthResponse("indexing", 0, 0, 0, 0, 0, progress.Done, progress.Total,
                progress.DoneBytes, progress.TotalBytes, progress.HashBytesPerSecond / 1048576.0, progress.Eta?.TotalSeconds));
        var volume = library.Volume;
        return Results.Json(new HealthResponse("ready", volume.Games.Length, volume.GodPackages.Length,
            volume.ContentPackages.Length, library.Excluded.Count, library.Warnings.Count, progress.Done, progress.Total,
            progress.DoneBytes, progress.TotalBytes));
    }

    private IResult Manifest(HttpContext context)
    {
        var response = context.Response;
        if (webKey is not null && !BasicAuth.Authenticate(context, webKey))
            return Results.Empty;
        if (host.Library is not { } library)
            return Indexing(response, "The library is still being indexed.");
        var volume = library.Volume;
        return Results.Json(new ManifestResponse(library.Snapshot, library.Disk.Length,
            library.Disk.SectorBytes, volume.Games, volume.GodPackages, volume.ContentPackages,
            library.Excluded, library.Warnings, library.Duplicates));
    }

    private static IResult Indexing<T>(HttpResponse response, T body)
    {
        response.Headers.RetryAfter = "5";
        return Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}
