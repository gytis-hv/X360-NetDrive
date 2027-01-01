using System.Buffers.Binary;
using System.Security.Cryptography;
using X360NetDrive.Server.Fat;

namespace X360NetDrive.Server.Pis;

/// <summary>How a Pi answered this server's offer of a drive.</summary>
internal enum PiAnswer
{
    /// <summary>The Pi is starting the drive; the connection now carries block requests.</summary>
    Serving,
    /// <summary>The Pi is already serving another server that holds the key.</summary>
    Busy,
    /// <summary>The Pi could not start its block device.</summary>
    Failed,
    /// <summary>The Pi does not hold this server's key.</summary>
    WrongKey
}

/// <summary>
/// The handshake on a connection this server opens to a Pi. Integers are big-endian.
/// <code>
/// server: "X360NBD1" | server nonce (32)
/// pi:     pi nonce (32) | HMAC(key, "x360-netdrive pi" | server nonce | pi nonce)
/// server: drive bytes (8) | sector bytes (4) |
///         HMAC(key, "x360-netdrive server" | server nonce | pi nonce | drive bytes | sector bytes)
/// pi:     status (1)
/// </code>
/// Each end proves it holds the key over a nonce the other chose, so neither a recording nor a reflected
/// message is accepted. The key authenticates the two ends; it does not encrypt or sign the disk data
/// that follows. The Pi's half is rpi/agent/link.go.
/// </summary>
internal static class PiLink
{
    private const string RolePi = "x360-netdrive pi";
    private const string RoleServer = "x360-netdrive server";
    private const int NonceBytes = 32;
    private const int MacBytes = 32;
    private static ReadOnlySpan<byte> Magic => "X360NBD1"u8;

    public static async Task<PiAnswer> OfferAsync(Stream pi, SharedKey key, long driveBytes, CancellationToken cancellation)
    {
        var serverNonce = RandomNumberGenerator.GetBytes(NonceBytes);
        await pi.WriteAsync((byte[])[.. Magic, .. serverNonce], cancellation);

        var reply = new byte[NonceBytes + MacBytes];
        await pi.ReadExactlyAsync(reply, cancellation);
        var piNonce = reply[..NonceBytes];
        if (!CryptographicOperations.FixedTimeEquals(reply.AsSpan(NonceBytes), key.SignLink(RolePi, serverNonce, piNonce)))
            return PiAnswer.WrongKey;

        var offer = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(offer, driveBytes);
        BinaryPrimitives.WriteInt32BigEndian(offer.AsSpan(8), Fat32Disk.SectorSize);
        await pi.WriteAsync((byte[])[.. offer, .. key.SignLink(RoleServer, serverNonce, piNonce, offer)], cancellation);

        var status = new byte[1];
        await pi.ReadExactlyAsync(status, cancellation);
        return status[0] switch
        {
            0 => PiAnswer.Serving,
            1 => PiAnswer.Busy,
            2 => PiAnswer.Failed,
            _ => throw new InvalidDataException($"The Pi answered with unknown status {status[0]}.")
        };
    }
}
