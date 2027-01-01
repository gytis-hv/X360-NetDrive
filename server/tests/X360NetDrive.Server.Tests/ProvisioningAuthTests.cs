using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Http;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Pis;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

public sealed class ProvisioningAuthTests
{
    [Theory]
    [InlineData("", StatusCodes.Status401Unauthorized)]
    [InlineData(FakePi.Key, StatusCodes.Status401Unauthorized)]
    [InlineData(FakePi.WebKey, StatusCodes.Status200OK)]
    public async Task Page_RequiresWebKeyRatherThanPiKey(string key, int expected)
    {
        var pending = new TaskCompletionSource<GameLibrary>();
        using var host = new LibraryHost((_, cancellation) => pending.Task.WaitAsync(cancellation));
        var page = new LibraryPage(host, SharedKey.Parse(FakePi.WebKey),
            new PiLinkService(host, SharedKey.Parse(FakePi.Key), [], NullLogger.Instance));
        var context = PageRequest(authorized: key.Length != 0, key: key);

        await page.Handle(context);

        Assert.Equal(expected, context.Response.StatusCode);
        if (expected == StatusCodes.Status200OK)
            Assert.Equal("text/html; charset=utf-8", context.Response.ContentType);
        else
            Assert.Contains("Basic", context.Response.Headers.WWWAuthenticate.ToString());
    }

    [Theory]
    [InlineData("", StatusCodes.Status401Unauthorized)]
    [InlineData(FakePi.Key, StatusCodes.Status401Unauthorized)]
    [InlineData(FakePi.WebKey, StatusCodes.Status503ServiceUnavailable)]
    public async Task Manifest_RequiresWebKeyRatherThanPiKey(string key, int expected)
    {
        var pending = new TaskCompletionSource<GameLibrary>();
        using var host = new LibraryHost((_, cancellation) => pending.Task.WaitAsync(cancellation));
        await using var app = WebApplication.CreateBuilder().Build();
        new ExportEndpoints(host, SharedKey.Parse(FakePi.WebKey)).Map(app);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(candidate => candidate.RoutePattern.RawText == "/manifest");
        var context = PageRequest(authorized: key.Length != 0, key: key);
        context.Request.Path = "/manifest";
        context.RequestServices = app.Services;

        await endpoint.RequestDelegate!(context);

        Assert.Equal(expected, context.Response.StatusCode);
        if (expected == StatusCodes.Status401Unauthorized)
            Assert.Contains("Basic", context.Response.Headers.WWWAuthenticate.ToString());
        else
            Assert.Equal("5", context.Response.Headers.RetryAfter.ToString());
    }
}
