using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using X360NetDrive.Server.Pis;
using X360NetDrive.Server.Fat;
using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

public sealed class PiLinkTests
{
    private static readonly SharedKey Key = SharedKey.Parse(FakePi.Key);

    // The same vectors are asserted by the Pi agent's TestLinkMACMatchesTheServer and
    // TestDiscoveryReplyMatchesTheServer, so the two implementations cannot drift apart.
    private static readonly SharedKey VectorKey = SharedKey.Parse("0123456789abcdef0123456789abcdef");

    [Fact]
    public void SignLink_MatchesThePiAgent()
    {
        var serverNonce = Enumerable.Repeat((byte)0x11, 32).ToArray();
        var piNonce = Enumerable.Repeat((byte)0x22, 32).ToArray();
        var offer = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(offer, PiLinkService.StandardDriveBytes);
        BinaryPrimitives.WriteInt32BigEndian(offer.AsSpan(8), Fat32Disk.SectorSize);

        Assert.Equal("18acec8f78b09e75b869f29658bfebdd2334ee868f36d51784a4015ecd33d473",
            Convert.ToHexString(VectorKey.SignLink("x360-netdrive pi", serverNonce, piNonce)).ToLowerInvariant());
        Assert.Equal("4f2994cc43ee52d9c98f081a42bc1ef4288d9a11b296af7ec5737d4370781bb9",
            Convert.ToHexString(VectorKey.SignLink("x360-netdrive server", serverNonce, piNonce, offer)).ToLowerInvariant());
    }

    [Fact]
    public void ParseReply_AcceptsOnlyTheAddressThePiSigned()
    {
        string nonce = string.Concat(Enumerable.Repeat("ab", 32));
        string Reply(int port, string address, string? signedAddress = null) =>
            $"{port}:{address}:{Convert.ToHexString(VectorKey.SignDiscovery(nonce, port, signedAddress ?? address)).ToLowerInvariant()}";

        Assert.Equal(new PiAddress("192.168.1.20", 49833), PiDiscovery.ParseReply(VectorKey, nonce,
            "49833:192.168.1.20:98a845667de1c3fba4859457cf0a3eefa4daa9a2a8aaf57d221244e7882db886"));
        Assert.Equal(new PiAddress("192.168.1.20", 5000), PiDiscovery.ParseReply(VectorKey, nonce, Reply(5000, "192.168.1.20")));
        // A relayed reply names the relay's address, which the Pi never signed.
        Assert.Null(PiDiscovery.ParseReply(VectorKey, nonce, Reply(49833, "192.168.1.66", signedAddress: "192.168.1.20")));
        Assert.Null(PiDiscovery.ParseReply(VectorKey, "f" + nonce[1..], Reply(49833, "192.168.1.20")));
        Assert.Null(PiDiscovery.ParseReply(Key, nonce, Reply(49833, "192.168.1.20")));
        Assert.Null(PiDiscovery.ParseReply(VectorKey, nonce, Reply(0, "192.168.1.20")));
        Assert.Null(PiDiscovery.ParseReply(VectorKey, nonce, Reply(49833, "192.168.001.020")));
        Assert.Null(PiDiscovery.ParseReply(VectorKey, nonce, Reply(49833, "pi.local")));
        Assert.Null(PiDiscovery.ParseReply(VectorKey, nonce, Reply(49833, "192.168.1.20") + ":extra"));
        Assert.Null(PiDiscovery.ParseReply(VectorKey, nonce, ""));
    }

    [Fact]
    public async Task Discovery_KeepsListeningAfterAProbeReachesAHostThatIsNotAPi()
    {
        string nonce = string.Concat(Enumerable.Repeat("ab", 32));
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var pi = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int closedPort;
        using (var closed = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            closedPort = ((IPEndPoint)closed.Client.LocalEndPoint!).Port;
        // Nothing listens there, which Windows reports as a failure of the server's next receive.
        await server.SendAsync(new byte[] { 1 }, new IPEndPoint(IPAddress.Loopback, closedPort));
        await Task.Delay(100);
        var reply = $"49833:192.168.1.20:{Convert.ToHexString(VectorKey.SignDiscovery(nonce, 49833, "192.168.1.20")).ToLowerInvariant()}";
        await pi.SendAsync(System.Text.Encoding.ASCII.GetBytes(reply), (IPEndPoint)server.Client.LocalEndPoint!);

        var found = new HashSet<PiAddress>();
        await PiDiscovery.CollectAsync(server, VectorKey, nonce, found, TimeSpan.FromMilliseconds(500), CancellationToken.None);

        Assert.Equal([new PiAddress("192.168.1.20", 49833)], found);
    }

    [Theory]
    [InlineData("192.168.1.21", "255.255.255.0", "192.168.1.255")]
    [InlineData("198.18.37.21", "255.255.0.0", "198.18.255.255")]
    [InlineData("172.20.5.9", "255.255.255.240", "172.20.5.15")]
    // A point-to-point adapter: the address is its own broadcast address, and no probe is sent there.
    [InlineData("10.8.0.2", "255.255.255.255", "10.8.0.2")]
    public void Discovery_BroadcastsToTheWholeOfEachNetwork(string address, string mask, string broadcast) =>
        Assert.Equal(IPAddress.Parse(broadcast), PiDiscovery.BroadcastAddress(IPAddress.Parse(address), IPAddress.Parse(mask)));

    [Theory]
    [InlineData("192.168.1.60", "192.168.1.60", 49833)]
    [InlineData(" 192.168.1.60:5000 ", "192.168.1.60", 5000)]
    [InlineData("Pi.Local", "pi.local", 49833)]
    public void PiAddress_ParsesAHostWithAnOptionalPort(string text, string host, int port) =>
        Assert.Equal(new PiAddress(host, port), PiAddress.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData("http://192.168.1.60")]
    [InlineData("192.168.1.60:0")]
    [InlineData("192.168.1.60:port")]
    [InlineData("fe80::1")]
    [InlineData("192.168.1.60:49833:1")]
    public void PiAddress_RejectsAnythingElse(string text) =>
        Assert.Throws<ArgumentException>(() => PiAddress.Parse(text));

    [Fact]
    public void DriveBytes_IsFixedUntilTheLibraryOutgrowsIt()
    {
        Assert.Equal(4398046507008L, PiLinkService.StandardDriveBytes);
        Assert.Equal(PiLinkService.StandardDriveBytes, PiLinkService.DriveBytes(4096));
        Assert.Equal(PiLinkService.StandardDriveBytes, PiLinkService.DriveBytes(PiLinkService.StandardDriveBytes));
        Assert.Equal(Fat32Disk.MaximumDiskBytes, PiLinkService.DriveBytes(PiLinkService.StandardDriveBytes + 4096));
    }

    [Fact]
    public async Task Service_ServesTheLibraryToAPiHoldingTheKey()
    {
        await using var fixture = await ServiceFixture.StartAsync(1);
        var pi = fixture.Pis[0];

        var (link, driveBytes) = await pi.AcceptAsync();

        Assert.Equal(PiLinkService.StandardDriveBytes, driveBytes);
        var disk = fixture.Library.Disk;
        var (error, sector) = await pi.ReadAsync(link, 0, 4096);
        Assert.Equal(0u, error);
        Assert.Equal(new byte[] { 0x55, 0xAA }, sector[510..512]);
        // The drive is the disk followed by zeros, and a read may span the two.
        var expected = new byte[8192];
        await disk.ReadExactlyAsync(disk.Length - 4096, expected.AsMemory(0, 4096));
        Assert.Equal(expected, (await pi.ReadAsync(link, disk.Length - 4096, 8192)).Data);
        Assert.Equal(new byte[4096], (await pi.ReadAsync(link, driveBytes - 4096, 4096)).Data);
        Assert.Equal(22u, (await pi.ReadAsync(link, driveBytes, 4096)).Error);

        var status = await fixture.StatusAsync(pi, PiLinkState.Serving);
        Assert.Equal("Serving the library.", status.Detail);
        Assert.Equal(4096 + 8192 + 4096, status.BytesRead);
    }

    [Fact]
    public async Task Service_OffersNothingToAPiHoldingAnotherKey()
    {
        await using var fixture = await ServiceFixture.StartAsync(1);
        var pi = fixture.Pis[0];

        await Assert.ThrowsAsync<EndOfStreamException>(() => pi.AcceptAsync(key: FakePi.Key.Replace('0', '9')));

        var status = await fixture.StatusAsync(pi, PiLinkState.WrongKey);
        Assert.Contains("different key", status.Detail);
    }

    [Theory]
    [InlineData(1, PiLinkState.Busy, "another server")]
    [InlineData(2, PiLinkState.Failed, "could not start its drive")]
    public async Task Service_ReportsAPiThatRefusesTheDrive(byte answer, PiLinkState state, string detail)
    {
        await using var fixture = await ServiceFixture.StartAsync(1);
        var pi = fixture.Pis[0];

        var (link, _) = await pi.AcceptAsync(status: answer);

        Assert.Contains(detail, (await fixture.StatusAsync(pi, state)).Detail);
        Assert.True(await FakePi.ClosedAsync(link));
    }

    [Fact]
    public async Task Service_ReportsSomethingThatIsNotAPi()
    {
        await using var fixture = await ServiceFixture.StartAsync(1, accept: false);
        using var listener = new TcpListener(IPAddress.Loopback, fixture.Pis[0].Address.Port);
        fixture.Pis[0].Dispose();
        listener.Start();
        fixture.Run();

        using var client = await listener.AcceptTcpClientAsync();
        await client.GetStream().WriteAsync("HTTP/1.1 400 Bad Request\r\n\r\n"u8.ToArray());
        client.Close();

        Assert.Contains("handshake failed", (await fixture.StatusAsync(fixture.Pis[0], PiLinkState.Failed)).Detail);
    }

    [Fact]
    public async Task Service_ReconnectsWhenTheConnectionEnds()
    {
        await using var fixture = await ServiceFixture.StartAsync(1);
        var pi = fixture.Pis[0];
        var (first, _) = await pi.AcceptAsync();
        await fixture.StatusAsync(pi, PiLinkState.Serving);

        first.Close();
        var offline = await fixture.StatusAsync(pi, PiLinkState.Offline);
        Assert.Equal("The Pi closed the connection.", offline.Detail);

        var (second, _) = await pi.AcceptAsync();
        Assert.Equal(0u, (await pi.ReadAsync(second, 0, 4096)).Error);
        Assert.Equal(4096, (await fixture.StatusAsync(pi, PiLinkState.Serving)).BytesRead);
    }

    [Fact]
    public async Task Service_ReconfigurationDisconnectsAndReconnectsWithTheNewKey()
    {
        await using var fixture = await ServiceFixture.StartAsync(1);
        var pi = fixture.Pis[0];
        var (first, _) = await pi.AcceptAsync();
        await fixture.StatusAsync(pi, PiLinkState.Serving);
        const string replacement = "replacement-key-0123456789abcdef01234567";

        fixture.Service.Reconfigure(SharedKey.Parse(replacement), [pi.Address]);

        Assert.True(await FakePi.ClosedAsync(first));
        var (second, _) = await pi.AcceptAsync(replacement);
        Assert.Equal(0u, (await pi.ReadAsync(second, 0, 4096)).Error);
        await fixture.StatusAsync(pi, PiLinkState.Serving);
    }

    [Fact]
    public async Task Service_UnchangedConfigurationDoesNotDisconnect()
    {
        await using var fixture = await ServiceFixture.StartAsync(1);
        var pi = fixture.Pis[0];
        var (link, _) = await pi.AcceptAsync();
        await fixture.StatusAsync(pi, PiLinkState.Serving);

        fixture.Service.Reconfigure(Key, [pi.Address]);

        Assert.Equal(0u, (await pi.ReadAsync(link, 0, 4096)).Error);
        await fixture.StatusAsync(pi, PiLinkState.Serving);
    }

    [Fact]
    public async Task Service_ReconfigurationSwitchesFromManualAddressesToDiscovery()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteMixedLibraryFixtures(root);
        using var host = new LibraryHost(await OpenMixedLibrary(root, Path.Combine(temp.Path, "cache")));
        using var firstPi = new FakePi();
        using var discoveredPi = new FakePi();
        using var stopping = new CancellationTokenSource();
        var service = new PiLinkService(host, Key, [firstPi.Address], NullLogger.Instance)
        {
            SearchInterval = TimeSpan.FromMilliseconds(50),
            Find = (_, _) => Task.FromResult<IReadOnlyCollection<PiAddress>>([discoveredPi.Address])
        };
        var running = service.RunAsync(stopping.Token);
        try
        {
            var (first, _) = await firstPi.AcceptAsync();
            service.Reconfigure(Key, []);

            Assert.True(await FakePi.ClosedAsync(first));
            var (second, _) = await discoveredPi.AcceptAsync();
            Assert.True(service.Discovers);
            Assert.Equal(0u, (await discoveredPi.ReadAsync(second, 0, 4096)).Error);
        }
        finally
        {
            stopping.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    [Fact]
    public async Task Service_ServesSeveralPisAtOnce()
    {
        await using var fixture = await ServiceFixture.StartAsync(2);

        var first = await fixture.Pis[0].AcceptAsync();
        var second = await fixture.Pis[1].AcceptAsync();

        Assert.Equal((await fixture.Pis[0].ReadAsync(first.Link, 0, 4096)).Data,
            (await fixture.Pis[1].ReadAsync(second.Link, 0, 4096)).Data);
        await fixture.StatusAsync(fixture.Pis[0], PiLinkState.Serving);
        await fixture.StatusAsync(fixture.Pis[1], PiLinkState.Serving);
        Assert.Equal(2, fixture.Service.Statuses.Count);
        Assert.False(fixture.Service.Discovers);
    }

    [Fact]
    public async Task Service_ClosesItsConnectionsWhenItStops()
    {
        await using var fixture = await ServiceFixture.StartAsync(1);
        var (link, _) = await fixture.Pis[0].AcceptAsync();
        await fixture.StatusAsync(fixture.Pis[0], PiLinkState.Serving);

        await fixture.StopAsync();

        Assert.True(await FakePi.ClosedAsync(link));
    }

    [Fact]
    public async Task Service_ConnectsOnlyOnceTheLibraryIsOpen()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteMixedLibraryFixtures(root);
        var indexing = new TaskCompletionSource();
        using var host = new LibraryHost(async (_, cancellation) =>
        {
            await indexing.Task.WaitAsync(cancellation);
            return await OpenMixedLibrary(root, Path.Combine(temp.Path, "cache"));
        });
        using var pi = new FakePi();
        using var stopping = new CancellationTokenSource();
        var service = new PiLinkService(host, Key, [pi.Address], NullLogger.Instance);
        var running = service.RunAsync(stopping.Token);

        await Task.Delay(200);
        Assert.False(pi.Pending);
        Assert.Empty(service.Statuses);

        indexing.SetResult();
        var (link, _) = await pi.AcceptAsync();
        Assert.Equal(0u, (await pi.ReadAsync(link, 0, 4096)).Error);
        stopping.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Service_GivesAPiTheNewerLibraryOnlyOnceItsDriveIsIdle()
    {
        using var growing = await GrowingLibrary.StartAsync();
        var log = new RecordingLogger();
        using var pi = new FakePi();
        using var stopping = new CancellationTokenSource();
        var service = new PiLinkService(growing.Host, Key, [pi.Address], log)
        {
            SearchInterval = TimeSpan.FromMilliseconds(50),
            SwapCheckInterval = TimeSpan.FromMilliseconds(20),
            MinSessionBeforeSwap = TimeSpan.FromMilliseconds(300),
            IdleBeforeSwap = TimeSpan.FromMilliseconds(700)
        };
        var running = service.RunAsync(stopping.Token);
        try
        {
            var (first, _) = await pi.AcceptAsync();
            Assert.Equal(growing.InterimSector, (await pi.ReadAsync(first, growing.SectorAt, 4096)).Data);

            await growing.PublishFinalAsync();

            // The console is loading a game: a drive that is being read is not taken away, however long that goes on.
            for (var until = DateTime.UtcNow.AddMilliseconds(1500); DateTime.UtcNow < until; await Task.Delay(20))
                Assert.Equal(0u, (await pi.ReadAsync(first, 0, 4096)).Error);
            Assert.False(pi.Pending);
            Assert.Equal(PiLinkState.Serving, Assert.Single(service.Statuses).State);

            // At the dashboard nothing reads it: the Pi is hung up on, and connects again to the newer library.
            Assert.True(await FakePi.ClosedAsync(first));
            var (second, driveBytes) = await pi.AcceptAsync();
            Assert.Equal(PiLinkService.StandardDriveBytes, driveBytes);
            Assert.Equal(growing.FinalSector, (await pi.ReadAsync(second, growing.SectorAt, 4096)).Data);
            await EventuallyAsync(() => service.Statuses is [{ State: PiLinkState.Serving }]);
            Assert.Contains(log.Warnings, warning => warning.Contains("Reconnecting to present more of the library"));

            // What the Pi was given before is let go of once it is no longer being read.
            await EventuallyAsync(() => !IsOpenAsync(growing.Interim).GetAwaiter().GetResult());
            Assert.True(await IsOpenAsync(growing.Final));
            // And a Pi that has the newest library is left alone.
            await Task.Delay(1500);
            Assert.False(pi.Pending);
            Assert.Equal(0u, (await pi.ReadAsync(second, 0, 4096)).Error);
        }
        finally
        {
            stopping.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    [Fact]
    public async Task Service_LeavesAFreshConnectionAloneEvenWhenANewerLibraryExists()
    {
        using var growing = await GrowingLibrary.StartAsync();
        using var pi = new FakePi();
        using var stopping = new CancellationTokenSource();
        var service = new PiLinkService(growing.Host, Key, [pi.Address], NullLogger.Instance)
        {
            SearchInterval = TimeSpan.FromMilliseconds(50),
            SwapCheckInterval = TimeSpan.FromMilliseconds(20),
            MinSessionBeforeSwap = TimeSpan.FromSeconds(2),
            IdleBeforeSwap = TimeSpan.Zero
        };
        var running = service.RunAsync(stopping.Token);
        try
        {
            var (first, _) = await pi.AcceptAsync();
            var connected = Stopwatch.StartNew();
            await growing.PublishFinalAsync();

            // The drive has been idle since the start, but the console was only just given it.
            await Task.Delay(800);
            Assert.Equal(growing.InterimSector, (await pi.ReadAsync(first, growing.SectorAt, 4096)).Data);
            Assert.False(pi.Pending);

            Assert.True(await FakePi.ClosedAsync(first));
            Assert.True(connected.Elapsed >= TimeSpan.FromMilliseconds(1500), $"Hung up after {connected.Elapsed}.");
            var (second, _) = await pi.AcceptAsync();
            Assert.Equal(growing.FinalSector, (await pi.ReadAsync(second, growing.SectorAt, 4096)).Data);
        }
        finally
        {
            stopping.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    [Fact]
    public async Task Service_NeverHangsUpOnAPiWhoseLibraryIsTheNewest()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteMixedLibraryFixtures(root);
        using var host = new LibraryHost(await OpenMixedLibrary(root, Path.Combine(temp.Path, "cache")));
        using var pi = new FakePi();
        using var stopping = new CancellationTokenSource();
        var service = new PiLinkService(host, Key, [pi.Address], NullLogger.Instance)
        {
            SearchInterval = TimeSpan.FromMilliseconds(50),
            SwapCheckInterval = TimeSpan.FromMilliseconds(20),
            MinSessionBeforeSwap = TimeSpan.FromMilliseconds(100),
            IdleBeforeSwap = TimeSpan.FromMilliseconds(100)
        };
        var running = service.RunAsync(stopping.Token);
        try
        {
            var (link, _) = await pi.AcceptAsync();

            await Task.Delay(1000);

            Assert.False(pi.Pending);
            Assert.Equal(0u, (await pi.ReadAsync(link, 0, 4096)).Error);
        }
        finally
        {
            stopping.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    /// <summary>
    /// A host that first publishes a library of one of two images and later the whole library, as a first scan
    /// does. The two disks differ in their first sector, which is how a test sees which one a Pi is given.
    /// </summary>
    private sealed class GrowingLibrary : IDisposable
    {
        private readonly TemporaryDirectory temp;
        private readonly TaskCompletionSource<GameLibrary> finish;
        private readonly TaskCompletionSource<ScanProgress> began;

        private GrowingLibrary(TemporaryDirectory temp, GameLibrary interim, GameLibrary final, long sectorAt,
            byte[] interimSector, byte[] finalSector, TaskCompletionSource<GameLibrary> finish,
            TaskCompletionSource<ScanProgress> began, LibraryHost host)
        {
            (this.temp, Interim, Final, SectorAt, InterimSector, FinalSector) = (temp, interim, final, sectorAt, interimSector, finalSector);
            (this.finish, this.began, Host) = (finish, began, host);
        }

        public GameLibrary Interim { get; }
        public GameLibrary Final { get; }

        /// <summary>Where the two disks differ, and what each holds there.</summary>
        public long SectorAt { get; }
        public byte[] InterimSector { get; }
        public byte[] FinalSector { get; }
        public LibraryHost Host { get; }

        /// <summary>Returns with the library of the first image published (generation 1).</summary>
        public static async Task<GrowingLibrary> StartAsync()
        {
            var temp = new TemporaryDirectory();
            var partial = Path.Combine(temp.Path, "partial");
            WriteIso(partial, "xbox.iso", 0x11111111, 0xAAAA0001, 1, 1, 0x31);
            var whole = Path.Combine(temp.Path, "whole");
            WriteMixedLibraryFixtures(whole);
            var interim = await OpenRoot(partial, Path.Combine(temp.Path, "partial-cache"));
            var final = await OpenMixedLibrary(whole, Path.Combine(temp.Path, "whole-cache"));
            var (sectorAt, interimSector, finalSector) = await FirstDifferenceAsync(interim, final);

            var finish = new TaskCompletionSource<GameLibrary>();
            var began = new TaskCompletionSource<ScanProgress>();
            var host = new LibraryHost(async (progress, cancellation) =>
            {
                progress.Begin(2);
                began.SetResult(progress);
                return await finish.Task.WaitAsync(cancellation);
            }, (_, _) => Task.FromResult(interim), policy: new InterimPolicy(TimeSpan.FromMilliseconds(10), TimeSpan.Zero, 1));
            (await began.Task).Enter("xbox.iso", 0, 0).Dispose();
            await EventuallyAsync(() => host.Generation == 1);
            return new GrowingLibrary(temp, interim, final, sectorAt, interimSector, finalSector, finish, began, host);
        }

        /// <summary>The first sector (of the first 32 MiB: the volume is the same size for both, and its FAT, where they differ, comes after the partition offset) in which the two disks differ, and what each holds there.</summary>
        private static async Task<(long Offset, byte[] First, byte[] Second)> FirstDifferenceAsync(GameLibrary first, GameLibrary second)
        {
            var a = new byte[4096];
            var b = new byte[4096];
            for (long offset = 0; offset < 32L << 20; offset += 4096)
            {
                await first.Disk.ReadExactlyAsync(offset, a);
                await second.Disk.ReadExactlyAsync(offset, b);
                if (!a.AsSpan().SequenceEqual(b))
                    return (offset, a, b);
            }
            throw new InvalidOperationException("The two libraries' disks do not differ in their first 32 MiB.");
        }

        /// <summary>The scan ends: the whole library is published (generation 2).</summary>
        public async Task PublishFinalAsync()
        {
            finish.SetResult(Final);
            await EventuallyAsync(() => Host.Generation == 2);
        }

        public void Dispose()
        {
            Host.Dispose();
            temp.Dispose();
        }
    }

    [Fact]
    public async Task Service_ForgetsAPiItFoundOnceItStopsAnswering()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "library");
        WriteMixedLibraryFixtures(root);
        using var host = new LibraryHost(await OpenMixedLibrary(root, Path.Combine(temp.Path, "cache")));
        PiAddress gone;
        using (var closed = new TcpListener(IPAddress.Loopback, 0))
        {
            closed.Start();
            gone = new PiAddress("127.0.0.1", ((IPEndPoint)closed.LocalEndpoint).Port);
        }
        bool answering = true;
        var service = new PiLinkService(host, Key, [], NullLogger.Instance)
        {
            SearchInterval = TimeSpan.FromMilliseconds(20),
            ForgetAfter = TimeSpan.FromMilliseconds(300),
            Find = (_, _) => Task.FromResult<IReadOnlyCollection<PiAddress>>(Volatile.Read(ref answering) ? [gone] : [])
        };
        using var stopping = new CancellationTokenSource();
        var running = service.RunAsync(stopping.Token);

        // While it answers the search it stays listed, however long it has been unreachable.
        await EventuallyAsync(() => service.Statuses is [{ State: PiLinkState.Offline } status] && status.Pi == gone);
        await Task.Delay(600);
        Assert.Equal(gone, Assert.Single(service.Statuses).Pi);

        Volatile.Write(ref answering, false);
        await EventuallyAsync(() => service.Statuses.Count == 0);

        stopping.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task NbdServer_AnswersQueuedReadsInAnyOrder()
    {
        var bytes = new byte[64 * 4096];
        new Random(360).NextBytes(bytes);
        await using var session = await NbdSession.StartAsync(new MemoryVirtualFile("disk", bytes, DateTimeOffset.UnixEpoch), bytes.Length);
        var expected = new Dictionary<ulong, byte[]>();
        for (int block = 0; block < 32; block++)
            expected[await session.Pi.SendAsync(session.Link, block * 8192L, 8192)] = bytes[(block * 8192)..(block * 8192 + 8192)];

        while (expected.Count > 0)
        {
            var (handle, error, data) = await FakePi.ReceiveAsync(session.Link, 8192);
            Assert.Equal(0u, error);
            Assert.True(expected.Remove(handle, out var block));
            Assert.Equal(block, data);
        }
        Assert.Equal(32 * 8192, session.BytesRead);
    }

    [Fact]
    public async Task NbdServer_ReportsAnUnreadableBlockAndKeepsServing()
    {
        var disk = new UnreadableBlockFile(8 * 4096, unreadable: 4096);
        var log = new RecordingLogger();
        await using var session = await NbdSession.StartAsync(disk, disk.Length, log);

        Assert.Equal(5u, (await session.Pi.ReadAsync(session.Link, 4096, 4096)).Error);
        Assert.Equal(0u, (await session.Pi.ReadAsync(session.Link, 8192, 4096)).Error);
        // The Xbox retries, and a missing source fails every read: each is refused, one is logged.
        Assert.Equal(5u, (await session.Pi.ReadAsync(session.Link, 4096, 4096)).Error);
        Assert.Contains("4096 bytes at 4096", Assert.Single(log.Warnings));
    }

    [Theory]
    [InlineData(0, 0)] // an empty read
    [InlineData(0, 64 * 1024 * 1024)] // more than one request may carry
    [InlineData(3, 0)] // flush: the drive is read-only
    [InlineData(4, 4096)] // trim
    public async Task NbdServer_RefusesRequestsItCannotAnswerAndKeepsServing(ushort command, int length)
    {
        var disk = new MemoryVirtualFile("disk", new byte[8192], DateTimeOffset.UnixEpoch);
        await using var session = await NbdSession.StartAsync(disk, 8192);

        Assert.Equal(22u, (await session.Pi.ReadAsync(session.Link, 0, length, command)).Error);
        Assert.Equal(0u, (await session.Pi.ReadAsync(session.Link, 0, 4096)).Error);
    }

    [Fact]
    public async Task NbdServer_EndsWhenThePiDisconnects()
    {
        var disk = new MemoryVirtualFile("disk", new byte[8192], DateTimeOffset.UnixEpoch);
        await using (var session = await NbdSession.StartAsync(disk, 8192))
        {
            await session.Pi.SendAsync(session.Link, 0, 0, command: 2);
            await session.Serving.WaitAsync(TimeSpan.FromSeconds(20));
        }
        await using (var session = await NbdSession.StartAsync(disk, 8192))
        {
            session.Link.Close();
            await Assert.ThrowsAsync<EndOfStreamException>(() => session.Serving.WaitAsync(TimeSpan.FromSeconds(20)));
        }
    }

    [Theory]
    [InlineData(1, 0x25609513u)] // a write to the read-only drive
    [InlineData(0, 0x47455420u)] // not a block request at all
    public async Task NbdServer_EndsTheConnectionOnAProtocolViolation(ushort command, uint magic)
    {
        var disk = new MemoryVirtualFile("disk", new byte[8192], DateTimeOffset.UnixEpoch);
        await using var session = await NbdSession.StartAsync(disk, 8192);

        await session.Pi.SendAsync(session.Link, 0, 4096, command, magic);

        await Assert.ThrowsAsync<InvalidDataException>(() => session.Serving.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    private sealed class UnreadableBlockFile(long length, long unreadable) : VirtualFile("disk", DateTimeOffset.UnixEpoch)
    {
        public override long Length => length;

        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (offset == unreadable)
                throw new IOException("Source file changed after it was indexed.");
            buffer.Span.Clear();
            return ValueTask.FromResult(buffer.Length);
        }
    }

    /// <summary>An <see cref="NbdServer"/> serving one loopback connection, as it does once the handshake is over.</summary>
    private sealed class NbdSession(FakePi pi, TcpClient server, NetworkStream link) : IAsyncDisposable
    {
        private long bytesRead;

        public FakePi Pi => pi;
        public NetworkStream Link => link;
        public Task Serving { get; private set; } = Task.CompletedTask;
        public long BytesRead => Interlocked.Read(ref bytesRead);

        public static async Task<NbdSession> StartAsync(VirtualFile disk, long driveBytes, ILogger? logger = null)
        {
            var pi = new FakePi();
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var server = await listener.AcceptTcpClientAsync();
            var session = new NbdSession(pi, server, client.GetStream());
            session.Serving = NbdServer.ServeAsync(server.GetStream(), disk, driveBytes,
                bytes => Interlocked.Add(ref session.bytesRead, bytes), logger ?? NullLogger.Instance, CancellationToken.None);
            return session;
        }

        public async ValueTask DisposeAsync()
        {
            link.Close();
            try
            {
                await Serving.WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                // The connection ending is how a session stops.
            }
            server.Dispose();
            pi.Dispose();
        }
    }

    /// <summary>A link service pointed at fake Pis, with a real library behind it.</summary>
    private sealed class ServiceFixture(TemporaryDirectory temp, GameLibrary library, LibraryHost host, FakePi[] pis) : IAsyncDisposable
    {
        private readonly CancellationTokenSource stopping = new();
        private Task running = Task.CompletedTask;

        public GameLibrary Library => library;
        public FakePi[] Pis => pis;
        public PiLinkService Service { get; } = new(host, Key, [.. pis.Select(pi => pi.Address)], NullLogger.Instance)
        {
            SearchInterval = TimeSpan.FromMilliseconds(50),
            RefusalInterval = TimeSpan.FromMilliseconds(50)
        };

        public static async Task<ServiceFixture> StartAsync(int pis, bool accept = true)
        {
            var temp = new TemporaryDirectory();
            var root = Path.Combine(temp.Path, "library");
            WriteMixedLibraryFixtures(root);
            var library = await OpenMixedLibrary(root, Path.Combine(temp.Path, "cache"));
            var fixture = new ServiceFixture(temp, library, new LibraryHost(library),
                [.. Enumerable.Range(0, pis).Select(_ => new FakePi())]);
            if (accept)
                fixture.Run();
            return fixture;
        }

        public void Run() => running = Service.RunAsync(stopping.Token);

        /// <summary>Waits for the service to report <paramref name="state"/> for a Pi.</summary>
        public async Task<PiLinkStatus> StatusAsync(FakePi pi, PiLinkState state)
        {
            for (var deadline = DateTime.UtcNow.AddSeconds(20); ; await Task.Delay(10))
            {
                var status = Service.Statuses.SingleOrDefault(s => s.Pi == pi.Address);
                if (status?.State == state)
                    return status;
                Assert.True(DateTime.UtcNow < deadline, $"Pi is {status?.State.ToString() ?? "unknown"} ({status?.Detail}), not {state}.");
            }
        }

        public async Task StopAsync()
        {
            stopping.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(20));
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            foreach (var pi in pis)
                pi.Dispose();
            host.Dispose();
            temp.Dispose();
            stopping.Dispose();
        }
    }
}
