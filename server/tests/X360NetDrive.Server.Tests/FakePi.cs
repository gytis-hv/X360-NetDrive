using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using X360NetDrive.Server.Pis;

namespace X360NetDrive.Server.Tests;

/// <summary>
/// Stands in for a Pi: listens, answers the handshake as rpi/agent/link.go does, and then reads blocks
/// the way the Pi's kernel would. Written against the protocol, not against the server's own code.
/// </summary>
internal sealed class FakePi : IDisposable
{
    internal const string Key = "test-only-key-0123456789abcdef0123456789";
    internal const string WebKey = "web-ui-test-key-0123456789abcdef012345";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private ulong handle;

    public FakePi()
    {
        listener.Start();
        Address = new PiAddress("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
    }

    public PiAddress Address { get; }

    /// <summary>Whether a server is waiting to be accepted.</summary>
    public bool Pending => listener.Pending();

    /// <summary>
    /// Accepts a server and answers as a Pi holding <paramref name="key"/>. Returns the connection and the
    /// size of the drive offered. A server that finds the Pi's key wrong offers nothing and hangs up,
    /// which surfaces here as <see cref="EndOfStreamException"/>.
    /// </summary>
    public async Task<(NetworkStream Link, long DriveBytes)> AcceptAsync(string key = Key, byte status = 0)
    {
        using var patience = new CancellationTokenSource(Patience);
        var client = await listener.AcceptTcpClientAsync(patience.Token);
        var link = client.GetStream();
        var hello = new byte[40];
        await link.ReadExactlyAsync(hello, patience.Token);
        Assert.Equal("X360NBD1", Encoding.ASCII.GetString(hello, 0, 8));
        var serverNonce = hello[8..];
        var piNonce = RandomNumberGenerator.GetBytes(32);
        await link.WriteAsync((byte[])[.. piNonce, .. Sign(key, "x360-netdrive pi", serverNonce, piNonce)], patience.Token);
        var offer = new byte[44];
        await link.ReadExactlyAsync(offer, patience.Token);
        Assert.Equal(Sign(key, "x360-netdrive server", serverNonce, piNonce, offer[..12]), offer[12..]);
        Assert.Equal(4096, BinaryPrimitives.ReadInt32BigEndian(offer.AsSpan(8)));
        await link.WriteAsync(new[] { status }, patience.Token);
        return (link, BinaryPrimitives.ReadInt64BigEndian(offer));
    }

    private static byte[] Sign(string key, string role, params byte[][] parts) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), (byte[])[.. Encoding.ASCII.GetBytes(role), .. parts.SelectMany(part => part)]);

    /// <summary>Sends one block request without waiting for its answer; returns the handle it carries.</summary>
    public async Task<ulong> SendAsync(Stream link, long offset, int length, ushort command = 0, uint magic = 0x25609513)
    {
        var request = new byte[28];
        BinaryPrimitives.WriteUInt32BigEndian(request, magic);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(6), command);
        BinaryPrimitives.WriteUInt64BigEndian(request.AsSpan(8), ++handle);
        BinaryPrimitives.WriteInt64BigEndian(request.AsSpan(16), offset);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(24), length);
        await link.WriteAsync(request);
        return handle;
    }

    /// <summary>Reads one answer; <paramref name="length"/> is what the matching request asked for.</summary>
    public static async Task<(ulong Handle, uint Error, byte[] Data)> ReceiveAsync(Stream link, int length)
    {
        using var patience = new CancellationTokenSource(Patience);
        var reply = new byte[16];
        await link.ReadExactlyAsync(reply, patience.Token);
        Assert.Equal(0x67446698u, BinaryPrimitives.ReadUInt32BigEndian(reply));
        uint error = BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(4));
        var data = new byte[error == 0 ? length : 0];
        await link.ReadExactlyAsync(data, patience.Token);
        return (BinaryPrimitives.ReadUInt64BigEndian(reply.AsSpan(8)), error, data);
    }

    public async Task<(uint Error, byte[] Data)> ReadAsync(Stream link, long offset, int length, ushort command = 0)
    {
        ulong sent = await SendAsync(link, offset, length, command);
        var (answered, error, data) = await ReceiveAsync(link, length);
        Assert.Equal(sent, answered);
        return (error, data);
    }

    /// <summary>Whether the server has hung up.</summary>
    public static async Task<bool> ClosedAsync(Stream link)
    {
        using var patience = new CancellationTokenSource(Patience);
        try
        {
            return await link.ReadAsync(new byte[1], patience.Token) == 0;
        }
        catch (IOException)
        {
            return true;
        }
    }

    public void Dispose() => listener.Dispose();
}
