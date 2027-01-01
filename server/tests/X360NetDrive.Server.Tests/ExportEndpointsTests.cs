using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Http;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Pis;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

public sealed class ExportEndpointsTests
{
    [Fact]
    public async Task Endpoints_AnswerWhileIndexingAndDescribeTheLibraryOnceItIsOpen()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteMixedLibraryFixtures(root);
        var indexing = new TaskCompletionSource();
        using var host = new LibraryHost(async (progress, cancellation) =>
        {
            await indexing.Task.WaitAsync(cancellation);
            return await GameLibrary.OpenAsync(null, root, null, Path.Combine(temp.Path, "cache"),
                NullLogger.Instance, godRoot: root, progress: progress, cancellationToken: cancellation);
        });
        await using var app = await StartAsync(host);
        using var client = new HttpClient { BaseAddress = new Uri(Address(app)) };

        foreach (var path in new[] { "/health", "/manifest" })
        {
            using var waiting = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, waiting.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(5), waiting.Headers.RetryAfter?.Delta);
        }
        using (var health = JsonDocument.Parse(await ReadAsync(client, "/health", HttpStatusCode.ServiceUnavailable)))
            Assert.Equal("indexing", health.RootElement.GetProperty("status").GetString());

        indexing.SetResult();
        var library = await host.Opening;

        using (var health = JsonDocument.Parse(await ReadAsync(client, "/health", HttpStatusCode.OK)))
        {
            Assert.Equal("ready", health.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, health.RootElement.GetProperty("games").GetInt32());
            Assert.Equal(1, health.RootElement.GetProperty("isosIndexed").GetInt32());
            Assert.Equal(1, health.RootElement.GetProperty("isosTotal").GetInt32());
        }
        using var manifest = JsonDocument.Parse(await ReadAsync(client, "/manifest", HttpStatusCode.OK));
        Assert.Equal(library.Snapshot, manifest.RootElement.GetProperty("snapshot").GetString());
        Assert.Equal(library.Disk.Length, manifest.RootElement.GetProperty("diskBytes").GetInt64());
        Assert.Equal(4096, manifest.RootElement.GetProperty("sectorBytes").GetInt32());
        Assert.Equal(3, manifest.RootElement.GetProperty("contentPackages").GetArrayLength());
        var game = manifest.RootElement.GetProperty("games")[0];
        Assert.Equal("xbox.iso", game.GetProperty("source").GetString());
        Assert.Equal(library.Volume.Games[0].PackagePath, game.GetProperty("packagePath").GetString());
    }

    [Fact]
    public async Task Manifest_AsksForTheKeyWhenTheServerHasOne()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteMixedLibraryFixtures(root);
        using var host = new LibraryHost(await OpenMixedLibrary(root, Path.Combine(temp.Path, "cache")));
        await using var app = await StartAsync(host, SharedKey.Parse(FakePi.WebKey));
        using var client = new HttpClient { BaseAddress = new Uri(Address(app)) };

        // Counts are public; the names of the files in the library are not.
        await ReadAsync(client, "/health", HttpStatusCode.OK);
        using (var anonymous = await client.GetAsync("/manifest"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal("Basic", Assert.Single(anonymous.Headers.WwwAuthenticate).Scheme);
            Assert.Empty(await anonymous.Content.ReadAsStringAsync());
        }

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("admin:" + FakePi.WebKey)));
        using var manifest = JsonDocument.Parse(await ReadAsync(client, "/manifest", HttpStatusCode.OK));
        Assert.Equal(host.Library!.Snapshot, manifest.RootElement.GetProperty("snapshot").GetString());
    }

    [Fact]
    public async Task LibraryHost_ReportsAFailedScanAndStopsAnUnfinishedOne()
    {
        using (var failed = new LibraryHost((_, _) => Task.FromException<GameLibrary>(new InvalidDataException("bad library"))))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => failed.Opening);
            Assert.Null(failed.Library);
        }

        var cancelled = new TaskCompletionSource();
        var unfinished = new LibraryHost(async (_, cancellation) =>
        {
            using var registration = cancellation.Register(() => cancelled.SetResult());
            await Task.Delay(Timeout.Infinite, cancellation);
            throw new InvalidOperationException();
        });
        Assert.Null(unfinished.Library);
        unfinished.Dispose();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task<string> ReadAsync(HttpClient client, string path, HttpStatusCode expected)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(expected, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<WebApplication> StartAsync(LibraryHost host, SharedKey? key = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        new ExportEndpoints(host, key).Map(app);
        await app.StartAsync();
        return app;
    }

    private static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
}
