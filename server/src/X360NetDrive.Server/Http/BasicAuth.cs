using System.Net.Http.Headers;
using System.Text;
using X360NetDrive.Server.Pis;

namespace X360NetDrive.Server.Http;

/// <summary>The browser login: HTTP Basic with the user <c>admin</c> and the web UI key as the password.</summary>
internal static class BasicAuth
{
    private const string Realm = "Basic realm=\"X360 NetDrive\", charset=\"UTF-8\"";

    /// <summary>Writes a 401 challenge and returns false when the request lacks valid credentials.</summary>
    public static bool Authenticate(HttpContext context, SharedKey key)
    {
        if (Authorized(context.Request, key))
            return true;
        context.Response.Headers.WWWAuthenticate = Realm;
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return false;
    }

    private static bool Authorized(HttpRequest request, SharedKey key)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header) ||
            !string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase) || header.Parameter is null)
            return false;
        try
        {
            return key.MatchesBasicCredentials(Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter)));
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
