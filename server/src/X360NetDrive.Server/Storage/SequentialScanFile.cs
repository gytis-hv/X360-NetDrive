using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace X360NetDrive.Server.Storage;

/// <summary>
/// A file that is read once, front to back, to hash it. Reading it through the operating system's file cache
/// would fill the cache with an image that is never read again (a library of terabytes pushes out everything
/// else on the machine) without making the scan any faster, so on Windows it is opened with no buffering and read in
/// large aligned chunks, which a spinning disk serves as fast as it serves cached sequential reads. Where that is not
/// possible (another platform, a volume that refuses) <see cref="Open"/> gives the file opened for sequential
/// reading through the cache, as before.
/// Reads may be of any offset and length; the chunk is read again only when a read falls outside it.
/// </summary>
internal sealed class SequentialScanFile : VirtualFile, IDisposable
{
    /// <summary>What unbuffered reads must be aligned to (the largest sector size in use).</summary>
    private const int Alignment = 4096;
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    /// <summary>A multiple of <see cref="Alignment"/>, large enough that the disk is asked for long sequential runs.</summary>
    internal const int ChunkBytes = 8 * 1024 * 1024;

    private readonly LocalVirtualFile? cached;
    private readonly SafeFileHandle? handle;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly byte[]? storage;
    private readonly Memory<byte> chunk;
    private long chunkStart;
    private int chunkLength;

    private SequentialScanFile(string path, bool unbuffered) : base(Path.GetFileName(path), File.GetLastWriteTimeUtc(path))
    {
        if (!unbuffered)
        {
            cached = new LocalVirtualFile(path, sequentialScan: true);
            Length = cached.Length;
            return;
        }
        // The pinned object heap never moves its arrays, so an aligned stretch of one stays aligned.
        storage = GC.AllocateArray<byte>(ChunkBytes + Alignment, pinned: true);
        long address = (long)Marshal.UnsafeAddrOfPinnedArrayElement(storage, 0);
        chunk = storage.AsMemory((int)((Alignment - address % Alignment) % Alignment), ChunkBytes);
        SourceIo.Opened();
        handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous | NoBuffering);
        try
        {
            Length = RandomAccess.GetLength(handle);
            // Whether this volume takes unbuffered reads is found out now, not an hour into a scan.
            if (Length > 0)
                RandomAccess.Read(handle, chunk.Span[..Alignment], 0);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public override long Length { get; }

    /// <summary>
    /// Opens <paramref name="path"/> for a single sequential pass. With <paramref name="useFileCache"/> it is
    /// always read through the file cache.
    /// </summary>
    public static SequentialScanFile Open(string path, bool useFileCache = false)
    {
        if (!useFileCache && OperatingSystem.IsWindows())
        {
            try
            {
                return new SequentialScanFile(path, unbuffered: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // The path may simply be unreadable, in which case opening it the ordinary way says so; or the volume
                // (a network share, an unusual bridge) does not take unbuffered reads, and then this is how it is read.
            }
        }
        return new SequentialScanFile(path, unbuffered: false);
    }

    /// <summary>Whether this file bypasses the file cache.</summary>
    public bool IsUnbuffered => handle is not null;

    public override async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cached is not null)
            return await cached.ReadAsync(offset, buffer, cancellationToken);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset >= Length || buffer.IsEmpty)
            return 0;
        buffer = buffer[..(int)Math.Min(buffer.Length, Length - offset)];
        int copied = 0;
        await gate.WaitAsync(cancellationToken);
        try
        {
            while (copied < buffer.Length)
            {
                long position = offset + copied;
                if (position < chunkStart || position >= chunkStart + chunkLength)
                    await FillAsync(position, cancellationToken);
                int available = (int)(chunkStart + chunkLength - position);
                if (available <= 0)
                    break; // the file is shorter than it was
                int count = Math.Min(available, buffer.Length - copied);
                chunk.Slice((int)(position - chunkStart), count).CopyTo(buffer.Slice(copied, count));
                copied += count;
            }
        }
        finally
        {
            gate.Release();
        }
        return copied;
    }

    private async ValueTask FillAsync(long position, CancellationToken cancellationToken)
    {
        chunkLength = 0;
        long aligned = position & ~(long)(Alignment - 1);
        int read = await RandomAccess.ReadAsync(handle!, chunk, aligned, cancellationToken);
        SourceIo.Read(read);
        (chunkStart, chunkLength) = (aligned, read);
    }

    public void Dispose()
    {
        cached?.Dispose();
        handle?.Dispose();
        gate.Dispose();
    }
}
