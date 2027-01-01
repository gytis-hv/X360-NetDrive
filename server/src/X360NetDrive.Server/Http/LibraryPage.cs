using System.Security.Cryptography;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Pis;

namespace X360NetDrive.Server.Http;

/// <summary>HTTP front door for the authenticated library page and icons.</summary>
public sealed class LibraryPage(LibraryHost host, SharedKey webKey, PiLinkService links)
{
    public async Task Handle(HttpContext context)
    {
        var response = context.Response;
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        response.Headers.CacheControl = "no-store";
        response.Headers.ContentSecurityPolicy = $"default-src 'none'; img-src 'self'; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        response.Headers.XContentTypeOptions = "nosniff";
        if (!BasicAuth.Authenticate(context, webKey))
            return;
        response.ContentType = "text/html; charset=utf-8";
        await response.WriteAsync(LibraryPageHtml.Render(host, nonce, links.Statuses, links.Discovers,
            PiSetupPage.CreateFormToken(webKey), links.Configured,
            context.Request.Query["pi-settings"] == "saved"));
    }

    public async Task Icon(HttpContext context, string id)
    {
        if (!BasicAuth.Authenticate(context, webKey))
            return;
        var icon = host.Library?.Catalog.FirstOrDefault(game => game.Id == id)?.Icon;
        if (icon is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.Headers.XContentTypeOptions = "nosniff";
        // An icon belongs to one source file, which cannot change while the server runs.
        context.Response.Headers.CacheControl = "private, max-age=3600";
        context.Response.ContentType = "image/png";
        await context.Response.Body.WriteAsync(icon, context.RequestAborted);
    }
}
