using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using RecursiveAI.OneCompress;
using RecursiveAI.OneCompress.Lzx;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Iso;

internal static class XexImageReader
{
    // Public XEX format constants, not user credentials. Decoding never changes exported executable bytes.
    private static readonly byte[][] WrappingKeys =
    [
        Convert.FromHexString("20B185A59D28FDC340583FBB0896BF91"),
        new byte[16]
    ];

    public static async Task<byte[]> ReadResourceAsync(VirtualFile executable, long imageOffset,
        uint securityOffset, uint formatOffset, uint formatSize, ushort encryption, ushort compression,
        long start, int length, CancellationToken cancellationToken)
    {
        if (start + length > 512L * 1024 * 1024)
            throw new InvalidDataException("XEX title resource exceeds the 512 MiB image limit.");
        var format = new byte[(int)formatSize - 8];
        await executable.ReadExactlyAsync(formatOffset + 8L, format, cancellationToken);
        if (encryption == 0)
            return await DecodeAsync(null);

        var security = new byte[0x160];
        if (securityOffset < 24 || securityOffset > executable.Length - security.Length)
            throw new InvalidDataException("XEX title encryption security information lies outside the executable.");
        await executable.ReadExactlyAsync(securityOffset, security, cancellationToken);
        InvalidDataException? lastError = null;
        foreach (var wrappingKey in WrappingKeys)
        {
            using var wrappingAes = Aes.Create();
            wrappingAes.Key = wrappingKey;
            byte[] key = wrappingAes.DecryptCbc(security.AsSpan(0x150, 16), new byte[16], PaddingMode.None);
            try
            {
                var resource = await DecodeAsync(key);
                if (!resource.AsSpan(0, 4).SequenceEqual("XDBF"u8))
                    throw new InvalidDataException("Decoded XEX title resource is not XDBF metadata.");
                return resource;
            }
            catch (InvalidDataException error)
            {
                lastError = error;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
        throw new InvalidDataException($"Unable to decode encrypted XEX display-title metadata: {lastError?.Message}", lastError);

        async Task<byte[]> DecodeAsync(byte[]? key)
        {
            var resource = new byte[length];
            if (compression == 0)
                await ReadStoredAsync(executable, imageOffset, start, resource, key, cancellationToken);
            else if (compression == 1)
                await ReadBasicCompressedAsync(executable, imageOffset, format, start, resource, key, cancellationToken);
            else
                await ReadLzxResourceAsync(executable, imageOffset, securityOffset, format, start, resource, key,
                    cancellationToken);
            return resource;
        }
    }

    /// <summary>Basic compression: a list of (data, zero-fill) blocks that expand to the in-memory image.</summary>
    private static async Task ReadBasicCompressedAsync(VirtualFile executable, long imageOffset, byte[] format,
        long start, byte[] resource, byte[]? key, CancellationToken cancellationToken)
    {
        long length = resource.Length;
        long imagePosition = 0;
        long filePosition = 0;
        for (int block = 0; block < format.Length; block += 8)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint dataSize = Read32(format, block);
            uint zeroSize = Read32(format, block + 4);
            if (imageOffset + filePosition > executable.Length - dataSize)
                throw new InvalidDataException("XEX basic-compression block lies outside the executable.");
            long from = Math.Max(start, imagePosition);
            long to = Math.Min(start + length, imagePosition + dataSize);
            if (to > from)
                await ReadStoredAsync(executable, imageOffset, filePosition + from - imagePosition,
                    resource.AsMemory((int)(from - start), (int)(to - from)), key, cancellationToken);
            filePosition += dataSize;
            imagePosition += (long)dataSize + zeroSize;
        }
        if (start + length > imagePosition)
            throw new InvalidDataException("XEX display-title resource lies outside the expanded image.");
    }

    private static async Task ReadStoredAsync(VirtualFile executable, long imageOffset, long offset,
        Memory<byte> destination, byte[]? key, CancellationToken cancellationToken)
    {
        if (key is null)
        {
            if (imageOffset + offset > executable.Length - destination.Length)
                throw new InvalidDataException("XEX display-title resource lies outside the executable.");
            await executable.ReadExactlyAsync(imageOffset + offset, destination, cancellationToken);
            return;
        }
        using var aes = Aes.Create();
        aes.Key = key;
        await ReadDecryptedAsync(executable, imageOffset, offset, destination, aes, cancellationToken);
    }

    /// <summary>
    /// Reads and decrypts (AES-CBC, the IV being the 16 bytes before) the bytes at <paramref name="offset"/>. The
    /// cipher is the caller's, so that reading the many blocks of a chain does not make one for each; the scratch
    /// buffers come from the pool, since a block of the chain is read once and forgotten.
    /// </summary>
    private static async Task ReadDecryptedAsync(VirtualFile executable, long imageOffset, long offset,
        Memory<byte> destination, Aes aes, CancellationToken cancellationToken)
    {
        long aligned = offset & ~15L;
        int skip = (int)(offset - aligned);
        int count = (skip + destination.Length + 15) & ~15;
        if (imageOffset + aligned > executable.Length - count)
            throw new InvalidDataException("Encrypted XEX title data lies outside the executable.");
        var iv = new byte[16];
        if (aligned != 0)
            await executable.ReadExactlyAsync(imageOffset + aligned - 16, iv, cancellationToken);
        var scratch = ArrayPool<byte>.Shared.Rent(2 * count);
        try
        {
            await executable.ReadExactlyAsync(imageOffset + aligned, scratch.AsMemory(0, count), cancellationToken);
            aes.DecryptCbc(scratch.AsSpan(0, count), iv, scratch.AsSpan(count, count), PaddingMode.None);
            scratch.AsMemory(count + skip, destination.Length).CopyTo(destination);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static async Task ReadLzxResourceAsync(VirtualFile executable, long imageOffset, uint securityOffset,
        byte[] format, long start, Memory<byte> destination, byte[]? key, CancellationToken cancellationToken)
    {
        if (format.Length != 28)
            throw new InvalidDataException("Invalid XEX LZX compression information.");
        uint windowSize = Read32(format, 0);
        if (!BitOperations.IsPow2(windowSize) || windowSize is < 32768 or > 2097152)
            throw new InvalidDataException("Invalid XEX LZX window size.");
        var imageSizeBytes = new byte[4];
        if (securityOffset < 24 || securityOffset + 4L > executable.Length - 4)
            throw new InvalidDataException("XEX LZX image size lies outside the executable.");
        await executable.ReadExactlyAsync(securityOffset + 4L, imageSizeBytes, cancellationToken);
        uint imageSize = Read32(imageSizeBytes, 0);
        if (imageSize > 512 * 1024 * 1024 || start + destination.Length > imageSize)
            throw new InvalidDataException("XEX title resource lies outside the declared LZX image.");
        using var compressed = await ReadLzxChunksAsync(executable, imageOffset, Read32(format, 4),
            format.AsSpan(8, 20).ToArray(), key, cancellationToken);
        DecodeLzx(compressed.Written, windowSize, imageSize, start, destination, cancellationToken);
    }

    /// <summary>
    /// Follows the hash-chained blocks of stored data, verifying each against the hash its predecessor
    /// declared, and concatenates their LZX chunks. The whole chain is read and checked, as a title read from the
    /// image has always done, but with one cipher, one block buffer and one growing buffer for all of it: a large
    /// executable is hundreds of blocks, and allocating for each was most of what the scan of a library allocated.
    /// </summary>
    private static async Task<PooledBuffer> ReadLzxChunksAsync(VirtualFile executable, long imageOffset,
        uint blockSize, byte[] expectedHash, byte[]? key, CancellationToken cancellationToken)
    {
        long storedOffset = 0;
        var compressed = new PooledBuffer();
        byte[]? block = null;
        Aes? aes = null;
        try
        {
            if (key is not null)
            {
                aes = Aes.Create();
                aes.Key = key;
            }
            while (blockSize != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (blockSize is < 26 or > 16 * 1024 * 1024 || storedOffset + blockSize > 128L * 1024 * 1024)
                    throw new InvalidDataException("Invalid or oversized XEX LZX block chain.");
                int length = (int)blockSize;
                if (block is null || block.Length < length)
                {
                    if (block is not null)
                        ArrayPool<byte>.Shared.Return(block);
                    block = ArrayPool<byte>.Shared.Rent(length);
                }
                if (aes is null)
                    await ReadStoredAsync(executable, imageOffset, storedOffset, block.AsMemory(0, length), null, cancellationToken);
                else
                    await ReadDecryptedAsync(executable, imageOffset, storedOffset, block.AsMemory(0, length), aes, cancellationToken);
                blockSize = AppendChunks(block, length, expectedHash, compressed);
                storedOffset += length;
            }
            return compressed;
        }
        catch
        {
            compressed.Dispose();
            throw;
        }
        finally
        {
            aes?.Dispose();
            if (block is not null)
                ArrayPool<byte>.Shared.Return(block);
        }
    }

    /// <summary>
    /// Checks a block against the hash its predecessor declared, adds its chunks to <paramref name="compressed"/>, takes
    /// the hash its successor must have into <paramref name="expectedHash"/> and returns the successor's size (0 at the end).
    /// </summary>
    private static uint AppendChunks(byte[] storage, int length, byte[] expectedHash, PooledBuffer compressed)
    {
        var block = storage.AsSpan(0, length);
        Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
        SHA1.HashData(block, digest);
        if (!CryptographicOperations.FixedTimeEquals(digest, expectedHash))
            throw new InvalidDataException("XEX LZX block checksum does not match.");
        uint nextSize = Read32(block, 0);
        block.Slice(4, 20).CopyTo(expectedHash);
        int at = 24;
        bool terminated = false;
        while (at <= block.Length - 2)
        {
            ushort chunkSize = BinaryPrimitives.ReadUInt16BigEndian(block[at..]);
            at += 2;
            if (chunkSize == 0)
            {
                terminated = true;
                break;
            }
            if (at > block.Length - chunkSize)
                throw new InvalidDataException("XEX LZX chunk lies outside its block.");
            compressed.Write(block.Slice(at, chunkSize));
            at += chunkSize;
        }
        if (!terminated)
            throw new InvalidDataException("XEX LZX block has no chunk terminator.");
        return nextSize;
    }

    /// <summary>Decodes whole frames up to the end of the requested resource, keeping only its bytes.</summary>
    private static void DecodeLzx(ReadOnlySpan<byte> compressed, uint windowSize, uint imageSize, long start,
        Memory<byte> destination, CancellationToken cancellationToken)
    {
        var decoder = new LzxDecoder(BitOperations.Log2(windowSize),
            new LzxDecompressionOptions { MaxOutputSize = imageSize });
        var frame = new byte[LzxDecoder.FrameSize];
        int consumed = 0;
        long resourceEnd = start + destination.Length;
        try
        {
            for (long position = 0; position < resourceEnd; position += frame.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = (int)Math.Min(frame.Length, imageSize - position);
                // E8 translation needs the complete frame, even when the title ends
                // partway through it. Retain only the requested resource bytes.
                decoder.DecodeFrame(compressed[consumed..], frame.AsSpan(0, count), out int used);
                consumed += used;
                cancellationToken.ThrowIfCancellationRequested();
                long from = Math.Max(start, position);
                long to = Math.Min(resourceEnd, position + count);
                if (to > from)
                    frame.AsMemory((int)(from - position), (int)(to - from))
                        .CopyTo(destination[(int)(from - start)..]);
            }
        }
        catch (CompressionFormatException error)
        {
            throw new InvalidDataException("Malformed XEX LZX compressed data.", error);
        }
        catch (CompressionLimitException error)
        {
            throw new InvalidDataException("XEX LZX metadata decompression limit exceeded.", error);
        }
    }

    private static uint Read32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
}

/// <summary>A byte buffer that grows by renting larger arrays from the pool, for what is built once and read once.</summary>
internal sealed class PooledBuffer : IDisposable
{
    private byte[] storage = ArrayPool<byte>.Shared.Rent(256 * 1024);
    private int length;

    public ReadOnlySpan<byte> Written => storage.AsSpan(0, length);

    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (length + bytes.Length > storage.Length)
        {
            var larger = ArrayPool<byte>.Shared.Rent(Math.Max(storage.Length * 2, length + bytes.Length));
            storage.AsSpan(0, length).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(storage);
            storage = larger;
        }
        bytes.CopyTo(storage.AsSpan(length));
        length += bytes.Length;
    }

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(storage);
        storage = [];
        length = 0;
    }
}
