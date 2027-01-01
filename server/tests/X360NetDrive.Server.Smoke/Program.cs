using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: dotnet run --project server/tests/X360NetDrive.Server.Smoke -- <published executable>");
    return 2;
}

var executable = Path.GetFullPath(args[0]);
var root = Path.Combine(Path.GetTempPath(), $"x360-smoke-{Guid.NewGuid():N}");
try
{
    Directory.CreateDirectory(root);
    var isolated = Path.Combine(root, Path.GetFileName(executable));
    File.Copy(executable, isolated);
    if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(isolated, File.GetUnixFileMode(isolated) | UnixFileMode.UserExecute);

    var libraryRoot = Path.Combine(root, "library");
    var nested = Path.Combine(libraryRoot, "nested");
    Directory.CreateDirectory(nested);
    var iso = Path.Combine(nested, "smoke.iso");
    CreateIso(iso);
    CreateContentPackage(Path.Combine(nested, "addon"));
    await VerifyOptionsAreChecked(isolated, root, libraryRoot);
    await VerifyBusyAddressIsReported(isolated, root, libraryRoot);
    await VerifyAutomaticGod(isolated, root, libraryRoot, iso, useDefaultRoot: false);
    await VerifyAutomaticGod(isolated, root, libraryRoot, iso, useDefaultRoot: true);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}
finally
{
    for (var attempt = 0; Directory.Exists(root); attempt++)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 20 &&
            error is IOException or UnauthorizedAccessException)
        {
            await Task.Delay(250);
        }
    }
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static async Task<string> ReadAvailableOptions(StreamReader output)
{
    var first = await output.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
    var second = await output.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
    Require(first is not null && second is not null && second.StartsWith("With --scan-only", StringComparison.Ordinal),
        "Startup did not print the scan options.");
    string usage = first + "\n" + second;
    RequireAvailableOptions(usage);
    return usage;
}

static void RequireAvailableOptions(string line)
{
    string[] options =
    [
        "--library-root <directory>", "--cache <directory>", "--urls <address>",
        "--scan-workers <1-64>", "--scan-hash-workers <1-16>", "--scan-timings",
        "--serve-while-indexing", "--scan-only", "--scan-filter <text>", "--scan-skip-isos <count>",
        "--scan-max-isos <count>", "--scan-repeat <1-100>", "--scan-no-hash", "--scan-no-god",
        "--scan-fresh-cache", "--scan-report <file>", "--scan-trace-reads <file>",
        "--scan-cached-reads", "--scan-single-hash-gate", "--scan-plain"
    ];
    Require(line.StartsWith("Options: ", StringComparison.Ordinal) &&
        options.All(option => line.Contains(option, StringComparison.Ordinal)) &&
        line.Contains("current working directory", StringComparison.Ordinal) &&
        !line.Contains("--iso", StringComparison.Ordinal) && !line.Contains("--god-root", StringComparison.Ordinal) &&
        !line.Contains("--title", StringComparison.Ordinal) && !line.Contains("--key-file", StringComparison.Ordinal) &&
        !line.Contains("--pi", StringComparison.Ordinal),
        "Startup did not list the available command options and default library source");
}

static void CreateIso(string path)
{
    var image = new byte[0x12000];
    "MICROSOFT*XBOX*MEDIA"u8.CopyTo(image.AsSpan(0x10000));
    "MICROSOFT*XBOX*MEDIA"u8.CopyTo(image.AsSpan(0x107EC));
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x10014), 1);
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x10018), 128);
    var xex = image.AsSpan(3 * 2048, 64);
    "XEX2"u8.CopyTo(xex);
    BinaryPrimitives.WriteUInt32BigEndian(xex[20..], 1);
    BinaryPrimitives.WriteUInt32BigEndian(xex[24..], 0x00040006);
    BinaryPrimitives.WriteUInt32BigEndian(xex[28..], 40);
    BinaryPrimitives.WriteUInt32BigEndian(xex[40..], 0x12345678);
    BinaryPrimitives.WriteUInt32BigEndian(xex[52..], 0x87654321);
    new byte[] { 0x57, 0xA3, 1, 1 }.CopyTo(xex[56..]);
    var entry = image.AsSpan(2048);
    BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], 3);
    BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], 64);
    entry[13] = 11;
    "default.xex"u8.CopyTo(entry[14..]);
    File.WriteAllBytes(path, image);
}

static void CreateContentPackage(string path)
{
    var contents = new byte[0xb000];
    "LIVE"u8.CopyTo(contents);
    BinaryPrimitives.WriteUInt32BigEndian(contents.AsSpan(0x340), 0xad0e);
    BinaryPrimitives.WriteUInt32BigEndian(contents.AsSpan(0x344), 2);
    BinaryPrimitives.WriteUInt32BigEndian(contents.AsSpan(0x360), 0x87654321);
    contents[0x379] = 0x24;
    File.WriteAllBytes(path, contents);
}

static Process Start(string executable, string root, params string[] arguments)
{
    var start = new ProcessStartInfo(executable)
    {
        WorkingDirectory = root,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    start.Environment["DOTNET_NOLOGO"] = "1";
    foreach (var argument in arguments)
        start.ArgumentList.Add(argument);
    return Process.Start(start) ?? throw new InvalidOperationException("Failed to start server");
}

static async Task Stop(Process process)
{
    if (!process.HasExited)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
        }
    }
    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
}

static async Task VerifyOptionsAreChecked(string executable, string root, string libraryRoot)
{
    (string[] Arguments, string Expected)[] cases =
    [
        (["--library-root", libraryRoot, "--god-only", "true"], "Unknown option --god-only"),
        (["--library-root", libraryRoot, "extra"], "Unexpected argument 'extra'"),
        (["--library-root", libraryRoot, "--cache"], "--cache needs a value"),
        (["--iso", "game.iso"], "Unknown option --iso"),
        (["--iso-root", libraryRoot], "Unknown option --iso-root"),
        (["--god-root", libraryRoot], "Unknown option --god-root"),
        (["--title", "A Game"], "Unknown option --title"),
        (["--library-root", libraryRoot, "--urls", "https://localhost:8443"], "--urls: 'https://localhost:8443' is not an address"),
        (["--key-file", "key.txt"], "Unknown option --key-file"),
        (["--pi", "127.0.0.1"], "Unknown option --pi")
    ];
    foreach (var (arguments, expected) in cases)
    {
        using var process = Start(executable, root, arguments);
        var parameters = await ReadAvailableOptions(process.StandardOutput);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            var output = await stdout + await stderr;
            Require(parameters?.Contains(libraryRoot, StringComparison.Ordinal) != true &&
                parameters?.Contains("A Game", StringComparison.Ordinal) != true,
                "Startup echoed argument values instead of just listing available options");
            Require(process.ExitCode == 2 && output.Contains(expected, StringComparison.Ordinal),
                $"'{string.Join(' ', arguments)}' was not refused with '{expected}' (exit {process.ExitCode}): {output}");
        }
        finally
        {
            await Stop(process);
        }
    }
    Console.WriteLine($"PASS: VerifyOptionsAreChecked ({cases.Length} cases)");
}

/// <summary>An address that is already taken ends the server with one line, not a stack trace.</summary>
static async Task VerifyBusyAddressIsReported(string executable, string root, string libraryRoot)
{
    using var taken = new TcpListener(IPAddress.Loopback, 0);
    taken.Start();
    var address = $"http://127.0.0.1:{((IPEndPoint)taken.LocalEndpoint).Port}";
    string cache = Path.Combine(root, "busy-cache");
    var firstLogin = await VerifyBusyAddressAttempt(executable, root, libraryRoot, cache, address);
    var secondLogin = await VerifyBusyAddressAttempt(executable, root, libraryRoot, cache, address);
    Require(firstLogin == secondLogin, "The persisted web UI login changed between startups");
    Console.WriteLine("PASS: VerifyBusyAddressIsReported (web UI login printed on every startup)");
}

static async Task<string> VerifyBusyAddressAttempt(string executable, string root, string libraryRoot, string cache, string address)
{
    string[] arguments = ["--library-root", libraryRoot, "--cache", cache, "--urls", address];
    using var process = Start(executable, root, arguments);
    _ = await ReadAvailableOptions(process.StandardOutput);
    var startup = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    const string loginPrefix = "Web UI login: admin / ";
    try
    {
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var output = await stdout + await stderr;
        if (startup is null || !startup.StartsWith(loginPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"The server did not print the web UI login: {output}");
        Require(process.ExitCode == 1 && output.Contains("could not listen", StringComparison.Ordinal) &&
            output.Contains(address, StringComparison.Ordinal) && !output.Contains("   at ", StringComparison.Ordinal),
            $"A taken address was not reported plainly (exit {process.ExitCode}): {output}");
        return startup;
    }
    finally
    {
        await Stop(process);
    }
}

static async Task VerifyAutomaticGod(string executable, string root, string libraryRoot, string iso, bool useDefaultRoot)
{
    const int sectorBytes = 4096;
    const long driveBytes = 4398046507008;
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    var address = $"http://127.0.0.1:{port}";
    const string key = "test-only-key-0123456789abcdef0123456789";
    // This program plays the Pi: it only listens, and the server must find its way in.
    using var pi = new TcpListener(IPAddress.Loopback, 0);
    pi.Start();
    string[] arguments = [.. (useDefaultRoot ? Array.Empty<string>() : new[] { "--library-root", libraryRoot }),
        "--cache", Path.Combine(root, "cache"), "--urls", address];
    using var process = Start(executable, useDefaultRoot ? libraryRoot : root, arguments);
    _ = await ReadAvailableOptions(process.StandardOutput);
    const string webKeyPrefix = "Web UI login: admin / ";
    var startup = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
    if (startup is null || !startup.StartsWith(webKeyPrefix, StringComparison.Ordinal))
        throw new InvalidOperationException("The startup did not print the web UI login.");
    var webKey = startup[webKeyPrefix.Length..].Split(' ')[0];
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(10) };
    try
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        JsonDocument? health = null;
        while (health is null)
        {
            if (process.HasExited)
                throw new InvalidOperationException($"Server exited before readiness: {process.ExitCode}");
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                attempt.CancelAfter(TimeSpan.FromSeconds(2));
                using var response = await client.GetAsync("/health", attempt.Token);
                response.EnsureSuccessStatusCode();
                health = JsonDocument.Parse(await response.Content.ReadAsStringAsync(attempt.Token));
            }
            catch (Exception error) when ((error is HttpRequestException or TaskCanceledException) && !deadline.IsCancellationRequested)
            {
                await Task.Delay(500, deadline.Token);
            }
        }
        using (health)
        {
            Require(health.RootElement.GetProperty("status").GetString() == "ready" &&
                health.RootElement.GetProperty("games").GetInt32() == 1, "Unexpected health response");
        }
        string piAddress = $"127.0.0.1:{((IPEndPoint)pi.LocalEndpoint).Port}";
        await ConfigurePi(client, webKey, key, piAddress);
        using (var anonymous = await client.GetAsync("/manifest"))
            Require(anonymous.StatusCode == HttpStatusCode.Unauthorized, "The manifest was given out without the key");
        using var manifestRequest = new HttpRequestMessage(HttpMethod.Get, "/manifest");
        manifestRequest.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + webKey)));
        using var manifestResponse = await client.SendAsync(manifestRequest);
        using var manifest = JsonDocument.Parse(await manifestResponse.Content.ReadAsStringAsync());
        var disk = manifest.RootElement;
        Require(disk.GetProperty("sectorBytes").GetInt32() == sectorBytes, "Unexpected sector size");
        Require(disk.GetProperty("games")[0].GetProperty("packagePath").GetString()
            == "Content/0000000000000000/87654321/00007000/12345678", "Unexpected GOD path");
        Require(disk.GetProperty("games")[0].GetProperty("source").GetString() == "nested/smoke.iso" &&
            disk.GetProperty("contentPackages").GetArrayLength() == 1 &&
            disk.GetProperty("contentPackages")[0].GetProperty("packagePath").GetString()
                == "Content/0000000000000000/87654321/00000002/addon",
            "The library root did not recursively import both ISO and STFS content");

        using var server = await pi.AcceptTcpClientAsync(deadline.Token);
        var link = server.GetStream();
        Require(await AnswerAsPi(link, key, deadline.Token) == driveBytes, "The server offered a drive of unexpected size");
        ulong handle = 0;

        async Task<byte[]> ReadRange(long offset, int length)
        {
            var request = new byte[28];
            BinaryPrimitives.WriteUInt32BigEndian(request, 0x25609513);
            BinaryPrimitives.WriteUInt64BigEndian(request.AsSpan(8), ++handle);
            BinaryPrimitives.WriteInt64BigEndian(request.AsSpan(16), offset);
            BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(24), length);
            await link.WriteAsync(request, deadline.Token);
            var reply = new byte[16];
            await link.ReadExactlyAsync(reply, deadline.Token);
            Require(BinaryPrimitives.ReadUInt32BigEndian(reply) == 0x67446698 &&
                BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(4)) == 0 &&
                BinaryPrimitives.ReadUInt64BigEndian(reply.AsSpan(8)) == handle,
                $"Invalid block reply at {offset}: {Convert.ToHexString(reply)}");
            var data = new byte[length];
            await link.ReadExactlyAsync(data, deadline.Token);
            return data;
        }

        await VerifyLibraryPage(client, webKey, key, piAddress);
        Require((await ReadRange(driveBytes - sectorBytes, sectorBytes)).All(value => value == 0),
            "The drive is not padded with zeros after the disk");
        var mbr = await ReadRange(0, 512);
        Require(mbr[510] == 0x55 && mbr[511] == 0xAA, "Invalid MBR signature");
        var partition = (long)U32(mbr, 454) * sectorBytes;
        var boot = await ReadRange(partition, 512);
        var sectorSize = U16(boot, 11);
        Require(sectorSize == sectorBytes, $"Unexpected FAT sector size: {sectorSize}");
        var clusterSize = sectorSize * boot[13];
        var dataStart = partition + ((long)U16(boot, 14) + (long)boot[16] * U32(boot, 36)) * sectorSize;
        var cluster = U32(boot, 44);
        byte[] directory = [];
        foreach (var alias in new[] { "CONTENT    ", "000000~1   ", "87654321   ", "00007000   ", "12345678   " })
        {
            directory = await ReadRange(dataStart + ((long)cluster - 2) * clusterSize, clusterSize);
            cluster = EntryCluster(FindEntry(directory, alias) ?? throw new InvalidOperationException($"Missing FAT entry {alias}"));
        }
        Require((await ReadRange(dataStart + ((long)cluster - 2) * clusterSize, 4)).AsSpan().SequenceEqual("LIVE"u8),
            "Generated GOD header was not readable");
        var dataEntry = FindEntry(directory, "123456~1DAT") ?? throw new InvalidOperationException("Missing GOD data directory");
        var dataCluster = EntryCluster(dataEntry);
        var dataDirectory = await ReadRange(dataStart + ((long)dataCluster - 2) * clusterSize, clusterSize);
        var part = FindEntry(dataDirectory, "DATA0000   ") ?? throw new InvalidOperationException("Missing GOD data part");
        var partCluster = EntryCluster(part);
        var expected = (await File.ReadAllBytesAsync(iso)).AsMemory(3 * 2048, 64);
        var actual = await ReadRange(dataStart + ((long)partCluster - 2) * clusterSize + 0x2000 + 3 * 2048, 64);
        Require(actual.AsSpan().SequenceEqual(expected.Span), "Generated GOD data did not contain the source executable");
        const string replacement = "replacement-key-0123456789abcdef01234567";
        await ConfigurePi(client, webKey, replacement, piAddress);
        Require(await link.ReadAsync(new byte[1], deadline.Token) == 0, "The old Pi connection was not closed on key change");
        using var reconnected = await pi.AcceptTcpClientAsync(deadline.Token);
        Require(await AnswerAsPi(reconnected.GetStream(), replacement, deadline.Token) == driveBytes,
            "The server did not reconnect with the updated Pi key");
        await VerifyLibraryPage(client, webKey, replacement, piAddress);
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "cache", "server-settings.json")));
        Require(saved.RootElement.GetProperty("piKey").GetString() == replacement &&
            saved.RootElement.GetProperty("pis")[0].GetString() == piAddress,
            "Pi settings were not persisted");
        await Stop(process);
        using var restarted = Start(executable, useDefaultRoot ? libraryRoot : root, arguments);
        _ = await ReadAvailableOptions(restarted.StandardOutput);
        var restartedLogin = await restarted.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var restartOutput = restarted.StandardOutput.ReadToEndAsync();
        var restartError = restarted.StandardError.ReadToEndAsync();
        try
        {
            Require(restartedLogin == startup, "The web UI login changed after restart");
            using var afterRestart = await pi.AcceptTcpClientAsync(deadline.Token);
            Require(await AnswerAsPi(afterRestart.GetStream(), replacement, deadline.Token) == driveBytes,
                "The saved Pi settings were not used after restart");
        }
        finally
        {
            await Stop(restarted);
            _ = await restartOutput;
            _ = await restartError;
        }
        Console.WriteLine($"PASS: VerifyAutomaticGod ({(useDefaultRoot ? "default" : "explicit")} library root; key handshake, 4096-byte sectors, FAT and XEX payload over the Pi link)");
    }
    catch
    {
        await Stop(process);
        Console.Error.WriteLine("Server output:\n" + await stdout + await stderr);
        throw;
    }
    finally
    {
        await Stop(process);
    }
}

static async Task ConfigurePi(HttpClient client, string webKey, string piKey, string piAddress)
{
    using var get = new HttpRequestMessage(HttpMethod.Get, "/");
    get.Headers.Authorization = new AuthenticationHeaderValue("Basic",
        Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + webKey)));
    using var page = await client.SendAsync(get);
    page.EnsureSuccessStatusCode();
    string html = await page.Content.ReadAsStringAsync();
    const string tokenPrefix = "name=\"csrf\" value=\"";
    int tokenStart = html.IndexOf(tokenPrefix, StringComparison.Ordinal);
    Require(tokenStart >= 0, "Pi settings form did not contain a CSRF token");
    tokenStart += tokenPrefix.Length;
    int tokenEnd = html.IndexOf('"', tokenStart);
    Require(tokenEnd > tokenStart, "Pi settings CSRF token was malformed");
    using var post = new HttpRequestMessage(HttpMethod.Post, "/settings/pis")
    {
        Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["csrf"] = WebUtility.HtmlDecode(html[tokenStart..tokenEnd]),
            ["piKey"] = piKey,
            ["addresses"] = piAddress
        })
    };
    post.Headers.Authorization = new AuthenticationHeaderValue("Basic",
        Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + webKey)));
    using var result = await client.SendAsync(post);
    Require(result.StatusCode == HttpStatusCode.SeeOther &&
        result.Headers.Location?.OriginalString == "/?pi-settings=saved",
        "Pi settings were not saved");
}

/// <summary>The Pi's half of the handshake; returns the size of the drive the server offered.</summary>
static async Task<long> AnswerAsPi(NetworkStream server, string key, CancellationToken cancellation)
{
    static byte[] Sign(string key, string role, params byte[][] parts) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), (byte[])[.. Encoding.ASCII.GetBytes(role), .. parts.SelectMany(part => part)]);

    var hello = new byte[40];
    await server.ReadExactlyAsync(hello, cancellation);
    Require(hello.AsSpan(0, 8).SequenceEqual("X360NBD1"u8), "The server did not open with the link greeting");
    var serverNonce = hello[8..];
    var piNonce = RandomNumberGenerator.GetBytes(32);
    await server.WriteAsync((byte[])[.. piNonce, .. Sign(key, "x360-netdrive pi", serverNonce, piNonce)], cancellation);
    var offer = new byte[44];
    await server.ReadExactlyAsync(offer, cancellation);
    Require(CryptographicOperations.FixedTimeEquals(offer.AsSpan(12),
        Sign(key, "x360-netdrive server", serverNonce, piNonce, offer[..12])), "The server did not prove it holds the key");
    Require(BinaryPrimitives.ReadInt32BigEndian(offer.AsSpan(8)) == 4096, "The server offered sectors that are not 4096 bytes");
    await server.WriteAsync(new byte[] { 0 }, cancellation);
    return BinaryPrimitives.ReadInt64BigEndian(offer);
}

static async Task VerifyLibraryPage(HttpClient client, string webKey, string piKey, string pi)
{
    using var unauthorized = await client.GetAsync("/");
    Require(unauthorized.StatusCode == HttpStatusCode.Unauthorized &&
        unauthorized.Headers.WwwAuthenticate.Any(header => header.Scheme == "Basic"),
        "Root did not require Basic authentication");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    string html;
    while (true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + webKey)));
        using var response = await client.SendAsync(request, deadline.Token);
        Require(response.StatusCode == HttpStatusCode.OK &&
            response.Content.Headers.ContentType?.MediaType == "text/html", "Authenticated root was not HTML");
        html = await response.Content.ReadAsStringAsync(deadline.Token);
        if (html.Contains(pi, StringComparison.Ordinal) && html.Contains("Serving the library.", StringComparison.Ordinal))
            break;
        await Task.Delay(50, deadline.Token);
    }
    Require(html.Contains("<title>Library | X360 NetDrive</title>", StringComparison.Ordinal) &&
        html.Contains("name=\"csrf\" value=\"", StringComparison.Ordinal) &&
        !html.Contains(piKey, StringComparison.Ordinal),
        "Authenticated root did not show the Pi being served");
    const string tokenPrefix = "name=\"csrf\" value=\"";
    var tokenStart = html.IndexOf(tokenPrefix, StringComparison.Ordinal) + tokenPrefix.Length;
    var tokenEnd = html.IndexOf('"', tokenStart);
    var token = html[tokenStart..tokenEnd];
    using var setup = new HttpRequestMessage(HttpMethod.Post, "/setup/pi")
    {
        Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["csrf"] = token,
            ["ssid"] = "Smoke $WiFi",
            ["password"] = "SmokePass123!",
            ["country"] = "LT"
        })
    };
    setup.Headers.Authorization = new AuthenticationHeaderValue("Basic",
        Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + webKey)));
    using var download = await client.SendAsync(setup);
    Require(download.StatusCode == HttpStatusCode.OK &&
        download.Content.Headers.ContentType?.MediaType == "application/zip" &&
        download.Headers.CacheControl?.NoStore == true, "Pi setup download was not a private ZIP");
    using var archiveStream = new MemoryStream(await download.Content.ReadAsByteArrayAsync());
    using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);
    var keyEntry = archive.GetEntry("x360-key.txt") ?? throw new InvalidOperationException("Pi key file missing from setup ZIP");
    using var keyReader = new StreamReader(keyEntry.Open());
    Require(await keyReader.ReadToEndAsync() == piKey + "\n", "Setup ZIP did not contain the Pi communication key");
    var configEntry = archive.GetEntry("x360-netdrive.txt") ?? throw new InvalidOperationException("Pi Wi-Fi file missing from setup ZIP");
    using var configReader = new StreamReader(configEntry.Open());
    var config = await configReader.ReadToEndAsync();
    Require(config.Contains("WIFI_SSID=\"Smoke \\$WiFi\"", StringComparison.Ordinal) &&
        config.Contains("WIFI_PASSWORD=\"SmokePass123!\"", StringComparison.Ordinal) &&
        config.Contains("WIFI_COUNTRY=\"LT\"", StringComparison.Ordinal),
        "Setup ZIP did not preserve the Wi-Fi settings safely");
    Console.WriteLine("PASS: VerifyLibraryPage (separate web key, Pi status, authenticated setup download)");
}

static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
static uint EntryCluster(byte[] entry) => ((uint)U16(entry, 20) << 16) | U16(entry, 26);

static byte[]? FindEntry(byte[] directory, string alias)
{
    var name = Encoding.ASCII.GetBytes(alias);
    for (var offset = 0; offset + 32 <= directory.Length; offset += 32)
        if (directory.AsSpan(offset, 11).SequenceEqual(name))
            return directory.AsSpan(offset, 32).ToArray();
    return null;
}
