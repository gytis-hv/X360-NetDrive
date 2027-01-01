using System.Buffers.Binary;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Pis;
using X360NetDrive.Server.Http;
using X360NetDrive.Server.Library;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

public sealed class LibraryPageTests
{
    private static readonly SharedKey Key = SharedKey.Parse(FakePi.Key);
    private static readonly SharedKey WebKey = SharedKey.Parse(FakePi.WebKey);

    [Fact]
    public async Task Handle_RequiresBasicCredentials()
    {
        using var fixture = await PageFixture.CreateAsync();
        var context = PageRequest(authorized: false);

        await fixture.Page.Handle(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.Contains("Basic", context.Response.Headers.WWWAuthenticate.ToString());
        Assert.Empty(Body(context));
    }

    [Fact]
    public async Task Handle_ListsEveryExposedGameAndRendersPiSetupForm()
    {
        using var fixture = await PageFixture.CreateAsync();

        var (status, html, context) = await fixture.GetAsync();

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Contains("<title>Library | X360 NetDrive</title>", html);
        Assert.Contains("xbox.iso", html);
        Assert.Contains("imports/legacy.data", html);
        Assert.Contains("Everything the server can expose is on the drive.", html);
        Assert.Contains("No Pi holding this server's key has answered yet.", html);
        Assert.Contains("<form method=\"post\" action=\"/setup/pi\"", html);
        Assert.Contains("<form method=\"post\" action=\"/settings/pis\"", html);
        Assert.Contains("Leave blank for automatic discovery.", html);
        Assert.DoesNotContain(FakePi.Key, html);
        Assert.Contains("Download Pi setup files", html);
        var countryInputs = System.Text.RegularExpressions.Regex.Matches(html,
            "<input\\b(?=[^>]*\\bname=\"country\")[^>]*>");
        string countryInput = Assert.Single(countryInputs.Cast<System.Text.RegularExpressions.Match>()).Value;
        Assert.Matches(@"\srequired(?:\s|/?>|=)", countryInput);
        Assert.DoesNotMatch(@"\svalue\s*=\s*(?:""[^""]+""|'[^']+'|[^\s""'>]+)", countryInput);
        Assert.Contains("pattern=\"[A-Za-z]{2}\"", countryInput);
        Assert.Contains("form-action 'self'", context.Response.Headers.ContentSecurityPolicy.ToString());
        var piKeyLogin = PageRequest(authorized: true, FakePi.Key);
        await fixture.Page.Handle(piKeyLogin);
        Assert.Equal(StatusCodes.Status401Unauthorized, piKeyLogin.Response.StatusCode);
    }

    [Fact]
    public async Task Handle_ListsSourcesThatLostTheirPackagePath()
    {
        using var fixture = await PageFixture.CreateAsync(root =>
        {
            WriteIso(root, "a.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x81);
            WriteIso(root, "b.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x82);
        });

        var (_, html, _) = await fixture.GetAsync();

        Assert.Contains("<summary>Excluded sources (1)</summary>", html);
        Assert.Contains("b.iso: Package path", html);
        Assert.Contains("already provided by a.iso", html);
    }

    [Fact]
    public async Task Handle_WhileIndexingShowsProgress()
    {
        var release = new TaskCompletionSource<GameLibrary>();
        using var host = new LibraryHost((_, cancellation) => release.Task.WaitAsync(cancellation));
        var control = new LibraryPage(host, WebKey, new PiLinkService(host, Key, [], NullLogger.Instance));

        var page = PageRequest(authorized: true);
        await control.Handle(page);

        var html = Body(page);
        Assert.Contains("Indexing the library: 0 of 0 ISO images. Reload this page to follow progress.", html);
        Assert.Contains("Pis are connected when indexing has finished.", html);
    }

    [Fact]
    public async Task Handle_WhileIndexingSaysWhatPisAlreadyHave()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteMixedLibraryFixtures(root);
        var interim = await OpenMixedLibrary(root, Path.Combine(temp.Path, "cache"));
        var release = new TaskCompletionSource<GameLibrary>();
        using var host = new LibraryHost((progress, cancellation) =>
        {
            progress.Begin(2);
            return release.Task.WaitAsync(cancellation);
        }, (_, _) => Task.FromResult(interim), policy: new InterimPolicy(TimeSpan.FromMilliseconds(10), TimeSpan.Zero, 1));
        await EventuallyAsync(() => host.Progress.Total == 2);
        host.Progress.Enter("a.iso", 0, 0).Dispose();
        await EventuallyAsync(() => host.Newest is not null);
        var control = new LibraryPage(host, WebKey, new PiLinkService(host, Key, [], NullLogger.Instance));

        var page = PageRequest(authorized: true);
        await control.Handle(page);

        var html = Body(page);
        Assert.Contains("Indexing the library: 1 of 2 ISO images", html);
        Assert.Contains($"The {interim.Games.Count} ISO game(s) indexed so far are available to Pis.", html);
        Assert.DoesNotContain("Pis are connected when indexing has finished.", html);
    }

    [Fact]
    public async Task Handle_WhileIndexingSaysNothingAboutPisBeforeAnythingIsAvailable()
    {
        var release = new TaskCompletionSource<GameLibrary>();
        using var host = new LibraryHost((_, cancellation) => release.Task.WaitAsync(cancellation));
        var control = new LibraryPage(host, WebKey, new PiLinkService(host, Key, [], NullLogger.Instance));

        var page = PageRequest(authorized: true);
        await control.Handle(page);

        Assert.DoesNotContain("indexed so far", Body(page));
    }

    [Fact]
    public async Task Handle_WhileIndexingShowsBytesAndTimeLeft()
    {
        var release = new TaskCompletionSource<GameLibrary>();
        using var host = new LibraryHost((_, cancellation) => release.Task.WaitAsync(cancellation));
        host.Progress.Begin(4, 4L << 30);
        host.Progress.Enter("done.iso", 1L << 30).Dispose();
        using var hashing = host.Progress.Enter("new.iso", 1L << 30);
        hashing.Queued(1L << 30);
        hashing.Started();
        Thread.Sleep(100);
        hashing.Scanned(256L << 20);
        var control = new LibraryPage(host, WebKey, new PiLinkService(host, Key, [], NullLogger.Instance));

        var page = PageRequest(authorized: true);
        await control.Handle(page);

        var html = Body(page);
        Assert.Contains("1 of 4 ISO images, 1.0 GB of 4.0 GB", html);
        Assert.Contains("reading new images at", html);
        Assert.Contains("left", html);
    }

    [Fact]
    public void Render_ShowsEveryPiAndWhatItIsDoing()
    {
        var release = new TaskCompletionSource<GameLibrary>();
        using var host = new LibraryHost((_, cancellation) => release.Task.WaitAsync(cancellation));
        var since = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

        var html = LibraryPageHtml.Render(host, "nonce",
        [
            new PiLinkStatus(new PiAddress("192.168.1.60", 49833), PiLinkState.Serving, "Serving the library.", since, 3 * 1048576 / 2),
            new PiLinkStatus(new PiAddress("192.168.1.61", 49833), PiLinkState.WrongKey, "The Pi holds a <different> key.", since, 0)
        ], discovers: true, piSetupToken: "csrf");

        Assert.Contains("<th scope=\"row\">192.168.1.60:49833</th><td>Serving the library.</td><td>2026-03-04 05:06</td><td>1.5 MiB</td>", html);
        Assert.Contains("<th scope=\"row\">192.168.1.61:49833</th><td>The Pi holds a &lt;different&gt; key.</td><td>2026-03-04 05:06</td><td></td>", html);
    }

    [Fact]
    public async Task Icon_RequiresCredentialsAndIsCacheable()
    {
        byte[] png = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3];
        using var fixture = await PageFixture.CreateAsync(root =>
        {
            var (header, _) = WriteExistingGod(root, "imports", "legacy", 0x22222222, 0x7000);
            var bytes = File.ReadAllBytes(header);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x1712), (uint)png.Length);
            png.CopyTo(bytes, 0x171a);
            File.WriteAllBytes(header, bytes);
        });
        var game = Assert.Single(fixture.Library.Catalog);
        Assert.True(game.HasIcon);

        var found = PageRequest(authorized: true);
        await fixture.Page.Icon(found, game.Id);
        Assert.Equal(StatusCodes.Status200OK, found.Response.StatusCode);
        Assert.Equal("image/png", found.Response.ContentType);
        Assert.Equal("private, max-age=3600", found.Response.Headers.CacheControl.ToString());
        Assert.Equal(png, ((MemoryStream)found.Response.Body).ToArray());

        var missing = PageRequest(authorized: true);
        await fixture.Page.Icon(missing, "not-a-game");
        Assert.Equal(StatusCodes.Status404NotFound, missing.Response.StatusCode);

        var anonymous = PageRequest(authorized: false);
        await fixture.Page.Icon(anonymous, game.Id);
        Assert.Equal(StatusCodes.Status401Unauthorized, anonymous.Response.StatusCode);
    }

    private static string Body(HttpContext context) =>
        Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    private sealed class PageFixture(TemporaryDirectory temp, GameLibrary library, LibraryPage page) : IDisposable
    {
        public GameLibrary Library => library;
        public LibraryPage Page => page;

        public static async Task<PageFixture> CreateAsync(Action<string>? write = null)
        {
            var temp = new TemporaryDirectory();
            var root = Path.Combine(temp.Path, "library");
            (write ?? WriteMixedLibraryFixtures)(root);
            var library = await GameLibrary.OpenAsync(null, root, null,
                Path.Combine(temp.Path, "cache"), NullLogger.Instance, godRoot: root);
            var host = new LibraryHost(library);
            // The link service is never run here, so no Pi is looked for.
            return new PageFixture(temp, library, new LibraryPage(host, WebKey, new PiLinkService(host, Key, [], NullLogger.Instance)));
        }

        public async Task<(int Status, string Html, HttpContext Context)> GetAsync()
        {
            var context = PageRequest(authorized: true);
            await Page.Handle(context);
            return (context.Response.StatusCode, Body(context), context);
        }

        public void Dispose()
        {
            library.Dispose();
            temp.Dispose();
        }
    }
}
