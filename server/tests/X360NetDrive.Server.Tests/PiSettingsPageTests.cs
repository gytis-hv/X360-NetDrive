using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Http;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Pis;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

public sealed class PiSettingsPageTests
{
    private static readonly SharedKey WebKey = SharedKey.Parse(FakePi.WebKey);

    [Fact]
    public async Task Save_UpdatesAndPersistsKeyAndAddressesWithoutChangingWebLogin()
    {
        using var temp = new TemporaryDirectory();
        string path = Path.Combine(temp.Path, "settings.json");
        var initial = new ServerSettings((await ServerSettingsStore.LoadOrCreateAsync(path)).Settings.PiKey, FakePi.WebKey);
        await ServerSettingsStore.SaveAsync(path, initial);
        using var host = PendingHost();
        var links = new PiLinkService(host, SharedKey.Parse(initial.PiKey), [], NullLogger.Instance);
        var settings = new PiConfiguration(path, initial, links);
        var page = new PiSettingsPage(WebKey, settings);
        var request = Request(FakePi.Key, "Pi.Local:5000,192.168.1.60,pi.local:5000");

        await page.Save(request);

        Assert.Equal(StatusCodes.Status303SeeOther, request.Response.StatusCode);
        Assert.Equal("/?pi-settings=saved", request.Response.Headers.Location.ToString());
        Assert.Equal("no-store", request.Response.Headers.CacheControl.ToString());
        Assert.Equal(FakePi.Key, settings.PiKey.Value);
        Assert.False(links.Discovers);
        Assert.Equal([new PiAddress("pi.local", 5000), new PiAddress("192.168.1.60", 49833)], links.Configured);
        var reloaded = (await ServerSettingsStore.LoadOrCreateAsync(path)).Settings;
        Assert.Equal(FakePi.Key, reloaded.PiKey);
        Assert.Equal(initial.WebKey, reloaded.WebKey);
        Assert.Equal(links.Configured, reloaded.Pis);

        var clear = Request("", "");
        await page.Save(clear);
        Assert.True(links.Discovers);
        Assert.Equal(FakePi.Key, (await ServerSettingsStore.LoadOrCreateAsync(path)).Settings.PiKey);
        Assert.Empty((await ServerSettingsStore.LoadOrCreateAsync(path)).Settings.Pis);
    }

    [Theory]
    [InlineData("", "127.0.0.1", false, false, StatusCodes.Status401Unauthorized)]
    [InlineData("short", "127.0.0.1", true, true, StatusCodes.Status400BadRequest)]
    [InlineData(FakePi.WebKey, "127.0.0.1", true, true, StatusCodes.Status400BadRequest)]
    [InlineData("", "http://127.0.0.1", true, true, StatusCodes.Status400BadRequest)]
    [InlineData("", "127.0.0.1", true, false, StatusCodes.Status400BadRequest)]
    public async Task Save_RejectsUnauthorizedInvalidOrForgedRequestsWithoutChangingSettings(
        string key, string addresses, bool authorized, bool validToken, int expected)
    {
        using var temp = new TemporaryDirectory();
        string path = Path.Combine(temp.Path, "settings.json");
        var initial = new ServerSettings((await ServerSettingsStore.LoadOrCreateAsync(path)).Settings.PiKey, FakePi.WebKey);
        await ServerSettingsStore.SaveAsync(path, initial);
        using var host = PendingHost();
        var links = new PiLinkService(host, SharedKey.Parse(initial.PiKey), [], NullLogger.Instance);
        var settings = new PiConfiguration(path, initial, links);
        string before = await File.ReadAllTextAsync(path);
        var context = Request(key, addresses, authorized, validToken);

        await new PiSettingsPage(WebKey, settings).Save(context);

        Assert.Equal(expected, context.Response.StatusCode);
        Assert.Equal(before, await File.ReadAllTextAsync(path));
        Assert.Equal(initial.PiKey, settings.PiKey.Value);
        Assert.True(links.Discovers);
    }

    [Fact]
    public async Task UpdateAsync_DoesNotChangeLiveSettingsWhenPersistenceFails()
    {
        using var temp = new TemporaryDirectory();
        string path = Path.Combine(temp.Path, "settings.json");
        var initial = (await ServerSettingsStore.LoadOrCreateAsync(path)).Settings;
        using var host = PendingHost();
        var links = new PiLinkService(host, SharedKey.Parse(initial.PiKey), [], NullLogger.Instance);
        var settings = new PiConfiguration(path, initial, links);
        File.Delete(path);

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            settings.UpdateAsync(FakePi.Key, [new PiAddress("pi.local", 49833)], CancellationToken.None));

        Assert.Equal(initial.PiKey, settings.PiKey.Value);
        Assert.True(links.Discovers);
    }

    [Fact]
    public async Task Save_RejectsOversizedAndNonFormRequests()
    {
        using var temp = new TemporaryDirectory();
        string path = Path.Combine(temp.Path, "settings.json");
        var initial = (await ServerSettingsStore.LoadOrCreateAsync(path)).Settings;
        using var host = PendingHost();
        var links = new PiLinkService(host, SharedKey.Parse(initial.PiKey), [], NullLogger.Instance);
        var page = new PiSettingsPage(WebKey, new PiConfiguration(path, initial, links));
        var oversized = Request("", "");
        oversized.Request.ContentLength = PiSetupPage.MaximumFormBytes + 1;
        var notForm = Request("", "");
        notForm.Request.ContentType = "application/json";

        await page.Save(oversized);
        await page.Save(notForm);

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, oversized.Response.StatusCode);
        Assert.Equal(StatusCodes.Status415UnsupportedMediaType, notForm.Response.StatusCode);
        Assert.Equal(initial.PiKey, (await ServerSettingsStore.LoadOrCreateAsync(path)).Settings.PiKey);
        Assert.True(links.Discovers);
    }

    private static LibraryHost PendingHost()
    {
        var pending = new TaskCompletionSource<GameLibrary>();
        return new LibraryHost((_, cancellation) => pending.Task.WaitAsync(cancellation));
    }

    private static DefaultHttpContext Request(string key, string addresses, bool authorized = true, bool validToken = true)
    {
        var context = PageRequest(authorized);
        context.Request.Method = "POST";
        context.Request.ContentType = "application/x-www-form-urlencoded";
        string token = validToken ? PiSetupPage.CreateFormToken(WebKey) : "invalid";
        string form = $"csrf={Uri.EscapeDataString(token)}&piKey={Uri.EscapeDataString(key)}" +
            $"&addresses={Uri.EscapeDataString(addresses)}";
        byte[] body = Encoding.UTF8.GetBytes(form);
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = body.Length;
        return context;
    }
}
