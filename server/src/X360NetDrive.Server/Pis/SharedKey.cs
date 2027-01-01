using System.Security.Cryptography;
using System.Text;

namespace X360NetDrive.Server.Pis;

/// <summary>
/// A validated server key. The Pi link and browser login use different instances of this type.
/// </summary>
public sealed class SharedKey
{
    public const string AdminUser = "admin";
    private readonly string value;
    private readonly byte[] key;

    private SharedKey(string value)
    {
        this.value = value;
        key = Encoding.UTF8.GetBytes(value);
    }

    internal string Value => value;

    public static SharedKey Generate() =>
        Parse(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());

    public static SharedKey Parse(string value)
    {
        if (value.Length is < 32 or > 128 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
            throw new ArgumentException("The key must contain 32-128 ASCII letters, digits, underscores or hyphens.");
        return new SharedKey(value);
    }

    /// <summary>Whether decoded HTTP Basic credentials (<c>user:password</c>) are the admin login.</summary>
    public bool MatchesBasicCredentials(string credentials) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(credentials)),
            SHA256.HashData(Encoding.UTF8.GetBytes($"{AdminUser}:{value}")));

    /// <summary>
    /// The MAC a Pi must return to prove it holds the key when answering a discovery probe. It covers the
    /// address and port the Pi listens on, so an answer cannot point this server at another host.
    /// </summary>
    public byte[] SignDiscovery(string nonce, int port, string address) =>
        HMACSHA256.HashData(key, Encoding.ASCII.GetBytes($"{nonce}:{port}:{address}"));

    /// <summary>
    /// The MAC one end of a link sends to prove it holds the key. <paramref name="role"/> differs for the
    /// two ends, so neither can answer the other's challenge by echoing it.
    /// </summary>
    public byte[] SignLink(string role, params ReadOnlySpan<byte[]> parts)
    {
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        mac.AppendData(Encoding.ASCII.GetBytes(role));
        foreach (var part in parts)
            mac.AppendData(part);
        return mac.GetHashAndReset();
    }
}
