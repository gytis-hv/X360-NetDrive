namespace X360NetDrive.Server.Pis;

/// <summary>Where a Pi listens for this server: an IPv4 address or host name, and a TCP port.</summary>
public readonly record struct PiAddress(string Host, int Port)
{
    /// <summary>The port a Pi listens on unless its agent was started with another.</summary>
    public const int DefaultPort = 49833;

    /// <summary>Parses <c>host</c> or <c>host:port</c>.</summary>
    public static PiAddress Parse(string text)
    {
        var parts = text.Trim().Split(':');
        int port = DefaultPort;
        if (parts.Length > 2 || Uri.CheckHostName(parts[0]) is not (UriHostNameType.IPv4 or UriHostNameType.Dns) ||
            (parts.Length == 2 && (!int.TryParse(parts[1], out port) || port is < 1 or > 65535)))
            throw new ArgumentException($"'{text}' is not a Pi address; use an IPv4 address or host name, optionally followed by :port.");
        return new PiAddress(parts[0].ToLowerInvariant(), port);
    }

    public override string ToString() => $"{Host}:{Port}";
}
