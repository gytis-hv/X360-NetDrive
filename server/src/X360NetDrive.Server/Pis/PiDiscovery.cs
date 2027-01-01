using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace X360NetDrive.Server.Pis;

/// <summary>Finds the Pis on the local networks that hold this server's key.</summary>
internal static class PiDiscovery
{
    public const int Port = 49832;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Broadcasts a fresh nonce on every IPv4 network and returns the Pis whose answers prove they hold
    /// the key. Answers from anything else are ignored. Returns nothing when there is no network.
    /// </summary>
    public static async Task<IReadOnlyCollection<PiAddress>> FindAsync(SharedKey key, CancellationToken cancellation)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var probe = Encoding.ASCII.GetBytes(nonce);
        var found = new HashSet<PiAddress>();
        int sent = 0;
        foreach (var broadcast in BroadcastAddresses())
        {
            try
            {
                await udp.SendAsync(probe, new IPEndPoint(broadcast, Port), cancellation);
                sent++;
            }
            catch (SocketException)
            {
                // That network went away between listing it and using it.
            }
        }
        if (sent > 0)
            await CollectAsync(udp, key, nonce, found, Window, cancellation);
        return found;
    }

    /// <summary>Adds every Pi that answers <paramref name="nonce"/> on <paramref name="udp"/> within the window.</summary>
    internal static async Task CollectAsync(UdpClient udp, SharedKey key, string nonce, HashSet<PiAddress> found,
        TimeSpan duration, CancellationToken cancellation)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        window.CancelAfter(duration);
        try
        {
            while (true)
            {
                UdpReceiveResult reply;
                try
                {
                    reply = await udp.ReceiveAsync(window.Token);
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // Windows reports here that a probe reached a host with nothing listening on the port.
                    // That says nothing about the Pis, whose answers may still be on their way.
                    continue;
                }
                if (ParseReply(key, nonce, Encoding.ASCII.GetString(reply.Buffer)) is { } pi)
                    found.Add(pi);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
        catch (SocketException) { }
    }

    private static HashSet<IPAddress> BroadcastAddresses()
    {
        var result = new HashSet<IPAddress>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
        {
            foreach (var address in adapter.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork || address.IPv4Mask is null ||
                    IPAddress.IsLoopback(address.Address))
                    continue;
                var broadcast = BroadcastAddress(address.Address, address.IPv4Mask);
                // A point-to-point adapter (a VPN, say) has no network to broadcast on: its "broadcast"
                // address is its own.
                if (!broadcast.Equals(address.Address))
                    result.Add(broadcast);
            }
        }
        return result;
    }

    internal static IPAddress BroadcastAddress(IPAddress address, IPAddress mask) =>
        new(address.GetAddressBytes().Zip(mask.GetAddressBytes(), (a, m) => (byte)(a | ~m)).ToArray());

    /// <summary>
    /// Validates <c>port:address:mac</c>. The MAC covers the address the Pi says it listens on, and that
    /// address (not the packet's source) is where this server connects, so a host that relays a genuine
    /// answer gains nothing: the connection still goes to the Pi, which must then prove it holds the key.
    /// </summary>
    internal static PiAddress? ParseReply(SharedKey key, string nonce, string reply)
    {
        var parts = reply.Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[0], out var port) || port is < 1 or > 65535 ||
            !IPAddress.TryParse(parts[1], out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.ToString() != parts[1])
            return null;
        byte[] received;
        try { received = Convert.FromHexString(parts[2]); }
        catch (FormatException) { return null; }
        return CryptographicOperations.FixedTimeEquals(received, key.SignDiscovery(nonce, port, parts[1]))
            ? new PiAddress(parts[1], port)
            : null;
    }
}
