using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using X360NetDrive.Server.Pis;

namespace X360NetDrive.Server.Http;

internal sealed class PiSetupPage(SharedKey webKey, Func<SharedKey> piKey)
{
    public PiSetupPage(SharedKey webKey, SharedKey piKey) : this(webKey, () => piKey) { }
    internal const int MaximumFormBytes = 16 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static string CreateFormToken(SharedKey webKey)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        byte[] signature = webKey.SignLink("x360-netdrive pi setup", nonce);
        return Convert.ToBase64String([.. nonce, .. signature]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public async Task Download(HttpContext context)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        response.Headers.XContentTypeOptions = "nosniff";
        if (!BasicAuth.Authenticate(context, webKey))
            return;
        if (!context.Request.HasFormContentType)
        {
            await Reject(context, StatusCodes.Status415UnsupportedMediaType, "Submit the Pi setup form.");
            return;
        }
        if (context.Request.ContentLength is > MaximumFormBytes)
        {
            await Reject(context, StatusCodes.Status413PayloadTooLarge, "The setup form is too large.");
            return;
        }

        IFormCollection form;
        try
        {
            form = await context.Request.ReadFormAsync(context.RequestAborted);
        }
        catch (InvalidDataException)
        {
            await Reject(context, StatusCodes.Status400BadRequest, "The setup form was invalid.");
            return;
        }
        if (form.Files.Count != 0 || !IsFormTokenValid(form["csrf"].ToString(), webKey))
        {
            await Reject(context, StatusCodes.Status400BadRequest, "The setup form expired or was invalid. Reload the page and try again.");
            return;
        }

        var (archive, error) = CreateArchive(piKey().Value, form["ssid"].ToString(),
            form["password"].ToString(), form["country"].ToString());
        if (error is not null)
        {
            await Reject(context, StatusCodes.Status400BadRequest, error);
            return;
        }
        if (archive is null)
            throw new InvalidOperationException("Validated Pi setup did not produce an archive.");

        response.ContentType = "application/zip";
        response.Headers.ContentDisposition = "attachment; filename=\"x360-netdrive-pi-config.zip\"";
        await response.Body.WriteAsync(archive, context.RequestAborted);
    }

    internal static bool IsFormTokenValid(string token, SharedKey webKey)
    {
        try
        {
            string base64 = token.Replace('-', '+').Replace('_', '/');
            base64 += new string('=', (4 - base64.Length % 4) % 4);
            byte[] data = Convert.FromBase64String(base64);
            if (data.Length != 64)
                return false;
            byte[] expected = webKey.SignLink("x360-netdrive pi setup", data.AsSpan(0, 32).ToArray());
            return CryptographicOperations.FixedTimeEquals(expected, data.AsSpan(32));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static (byte[]? Archive, string? Error) CreateArchive(string key, string ssid, string password, string country)
    {
        string? error = Validate(ssid, password, country);
        if (error is not null)
            return (null, error);

        string config = string.Join('\n',
            $"WIFI_SSID={ShellQuote(ssid)}",
            $"WIFI_PASSWORD={ShellQuote(password)}",
            $"WIFI_COUNTRY=\"{country.ToUpperInvariant()}\"",
            "IP_ADDRESS=\"dhcp\"",
            "IP_GATEWAY=\"\"",
            "IP_DNS=\"\"",
            "");
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddFile(zip, "x360-key.txt", key + "\n");
            AddFile(zip, "x360-netdrive.txt", config);
        }
        return (buffer.ToArray(), null);
    }

    private static string? Validate(string ssid, string password, string country)
    {
        if (HasControlCharacter(ssid) || ByteCount(ssid) is < 1 or > 32)
            return "Wi-Fi name must be 1-32 UTF-8 bytes and contain no control characters.";
        int passwordBytes = ByteCount(password);
        bool validPsk = passwordBytes is >= 8 and <= 63 ||
            passwordBytes == 64 && password.All(Uri.IsHexDigit);
        if (HasControlCharacter(password) || (!string.IsNullOrEmpty(password) && !validPsk))
            return "Wi-Fi password must be empty for an open network, 8-63 UTF-8 bytes, or a 64-digit hexadecimal key.";
        if (country.Length != 2 || !country.All(char.IsAsciiLetter))
            return "Wi-Fi country must be a two-letter country code, such as US or LT.";
        return null;
    }

    private static int ByteCount(string value)
    {
        try
        {
            return Utf8.GetByteCount(value);
        }
        catch (EncoderFallbackException)
        {
            return int.MaxValue;
        }
    }

    private static bool HasControlCharacter(string value) => value.Any(char.IsControl);

    private static string ShellQuote(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("$", "\\$").Replace("`", "\\`") + "\"";

    private static void AddFile(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static async Task Reject(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(message, context.RequestAborted);
    }
}
