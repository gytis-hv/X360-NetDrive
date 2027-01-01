using System.Security.Cryptography;
using System.Text;

namespace X360NetDrive.Server;

internal static class Hashing
{
    /// <summary>Lowercase hex of the first <paramref name="length"/> characters of SHA-256 over the UTF-8 text.</summary>
    public static string ShortHex(string text, int length) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..length];
}

internal static class Png
{
    /// <summary>The eight bytes every PNG file starts with.</summary>
    public static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];
}
