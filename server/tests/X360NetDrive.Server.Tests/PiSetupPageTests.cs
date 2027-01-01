using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Http;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Pis;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

public sealed class PiSetupPageTests
{
    private static readonly SharedKey WebKey = SharedKey.Parse(FakePi.WebKey);
    private static readonly SharedKey PiKey = SharedKey.Parse(FakePi.Key);
    private static readonly PiSetupPage Setup = new(WebKey, PiKey);

    [Fact]
    public async Task Download_RenderedFormTokenProducesZipWithPiKeyAndShellEscapedWifi()
    {
        var pending = new TaskCompletionSource<GameLibrary>();
        using var host = new LibraryHost((_, cancellation) => pending.Task.WaitAsync(cancellation));
        var page = new LibraryPage(host, WebKey, new PiLinkService(host, PiKey, [], NullLogger.Instance));
        var pageContext = PageRequest(authorized: true);
        await page.Handle(pageContext);
        string html = Encoding.UTF8.GetString(((MemoryStream)pageContext.Response.Body).ToArray());
        var match = Regex.Match(html, "name=\"csrf\" value=\"([^\"]+)\"");
        Assert.True(match.Success);
        string token = WebUtility.HtmlDecode(match.Groups[1].Value);
        var context = Request(token, "net\\\"$`'work", "pass\\\"$`'word", "lt");

        await Setup.Download(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("application/zip", context.Response.ContentType);
        Assert.Equal("attachment; filename=\"x360-netdrive-pi-config.zip\"", context.Response.Headers.ContentDisposition.ToString());
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        using var zip = new ZipArchive(new MemoryStream(((MemoryStream)context.Response.Body).ToArray()));
        Assert.Equal(new[] { "x360-key.txt", "x360-netdrive.txt" }, zip.Entries.Select(e => e.FullName).OrderBy(n => n).ToArray());
        Assert.Equal(FakePi.Key + "\n", ReadEntry(zip, "x360-key.txt"));
        Assert.Equal("WIFI_SSID=\"net\\\\\\\"\\$\\`'work\"\n" +
                     "WIFI_PASSWORD=\"pass\\\\\\\"\\$\\`'word\"\n" +
                     "WIFI_COUNTRY=\"LT\"\nIP_ADDRESS=\"dhcp\"\nIP_GATEWAY=\"\"\nIP_DNS=\"\"\n",
            ReadEntry(zip, "x360-netdrive.txt"));
    }

    [Theory]
    [InlineData("", StatusCodes.Status401Unauthorized)]
    [InlineData(FakePi.Key, StatusCodes.Status401Unauthorized)]
    [InlineData(FakePi.WebKey, StatusCodes.Status200OK)]
    public async Task Download_OnlyWebCredentialsAuthorizeSetup(string key, int status)
    {
        var context = Request(PiSetupPage.CreateFormToken(WebKey), "wifi", "password", "US", key);

        await Setup.Download(context);

        Assert.Equal(status, context.Response.StatusCode);
        if (status == StatusCodes.Status200OK)
            Assert.Equal("application/zip", context.Response.ContentType);
        else
            Assert.Empty(((MemoryStream)context.Response.Body).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    public async Task Download_RejectsMissingOrMalformedCsrfToken(string token)
    {
        var context = Request(token, "wifi", "password", "US");
        await Setup.Download(context);
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Contains("setup form expired or was invalid", Body(context));
    }

    [Fact]
    public async Task Download_RejectsTokenSignedForPiKey()
    {
        var context = Request(PiSetupPage.CreateFormToken(PiKey), "wifi", "password", "US");
        await Setup.Download(context);
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Contains("setup form expired or was invalid", Body(context));
    }

    [Fact]
    public async Task Download_RejectsNonFormContentAndOversizedForm()
    {
        var notForm = Request(PiSetupPage.CreateFormToken(WebKey), "wifi", "password", "US");
        notForm.Request.ContentType = "application/json";
        await Setup.Download(notForm);
        Assert.Equal(StatusCodes.Status415UnsupportedMediaType, notForm.Response.StatusCode);

        var oversized = Request(PiSetupPage.CreateFormToken(WebKey), "wifi", "password", "US");
        oversized.Request.ContentLength = PiSetupPage.MaximumFormBytes + 1;
        await Setup.Download(oversized);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, oversized.Response.StatusCode);
    }

    [Fact]
    public async Task Download_AcceptsFormAtMaximumSize()
    {
        var context = Request(PiSetupPage.CreateFormToken(WebKey), "wifi", "password", "US");
        context.Request.ContentLength = PiSetupPage.MaximumFormBytes;
        await Setup.Download(context);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("application/zip", context.Response.ContentType);
    }

    public static IEnumerable<object[]> InvalidValues()
    {
        yield return ["", "password", "US", "Wi-Fi name"];
        yield return [new string('a', 33), "password", "US", "Wi-Fi name"];
        yield return [new string('é', 17), "password", "US", "Wi-Fi name"];
        yield return ["wifi\nname", "password", "US", "Wi-Fi name"];
        yield return ["wifi", "1234567", "US", "Wi-Fi password"];
        yield return ["wifi", new string('é', 32), "US", "Wi-Fi password"];
        yield return ["wifi", new string('x', 64), "US", "Wi-Fi password"];
        yield return ["wifi", new string('a', 65), "US", "Wi-Fi password"];
        yield return ["wifi", "pass\nword", "US", "Wi-Fi password"];
        yield return ["wifi", "password", "", "Wi-Fi country"];
        yield return ["wifi", "password", "USA", "Wi-Fi country"];
        yield return ["wifi", "password", "U1", "Wi-Fi country"];
        yield return ["wifi", "password", "ÜS", "Wi-Fi country"];
    }

    [Theory]
    [MemberData(nameof(InvalidValues))]
    public async Task Download_RejectsInvalidWifiValues(string ssid, string password, string country, string error)
    {
        var context = Request(PiSetupPage.CreateFormToken(WebKey), ssid, password, country);
        await Setup.Download(context);
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.StartsWith(error, Body(context));
        Assert.NotEqual("application/zip", context.Response.ContentType);
    }

    public static IEnumerable<object[]> ValidBoundaries()
    {
        yield return ["a", ""];
        yield return ["wifi", new string('é', 4)];
        yield return [new string('a', 32), "12345678"];
        yield return [new string('é', 16), new string('x', 63)];
        yield return ["wifi", new string('a', 64)];
    }

    [Theory]
    [MemberData(nameof(ValidBoundaries))]
    public async Task Download_AcceptsWifiByteAndPasswordBoundaries(string ssid, string password)
    {
        var context = Request(PiSetupPage.CreateFormToken(WebKey), ssid, password, "us");
        await Setup.Download(context);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        using var zip = new ZipArchive(new MemoryStream(((MemoryStream)context.Response.Body).ToArray()));
        string config = ReadEntry(zip, "x360-netdrive.txt");
        Assert.Contains($"WIFI_SSID=\"{ssid}\"\n", config);
        Assert.Contains($"WIFI_PASSWORD=\"{password}\"\n", config);
        Assert.Contains("WIFI_COUNTRY=\"US\"\n", config);
    }

    private static DefaultHttpContext Request(string token, string ssid, string password, string country,
        string key = FakePi.WebKey)
    {
        var context = PageRequest(authorized: key.Length != 0, key: key);
        context.Request.Method = "POST";
        context.Request.ContentType = "application/x-www-form-urlencoded";
        string form = $"csrf={Uri.EscapeDataString(token)}&ssid={Uri.EscapeDataString(ssid)}" +
                      $"&password={Uri.EscapeDataString(password)}&country={Uri.EscapeDataString(country)}";
        byte[] body = Encoding.UTF8.GetBytes(form);
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = body.Length;
        return context;
    }

    private static string Body(HttpContext context) =>
        Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    private static string ReadEntry(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(Assert.IsType<ZipArchiveEntry>(zip.GetEntry(name)).Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
