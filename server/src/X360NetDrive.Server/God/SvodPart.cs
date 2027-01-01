using Microsoft.Win32.SafeHandles;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.God;

/// <summary>
/// Read-only access to the hash index file, opened once on first use and shared by every part.
/// An index loaded from a persistent cache is verified once, before its first read is served.
/// </summary>
internal sealed class SvodIndexFile(string path, Func<Task>? verify = null) : IDisposable
{
    private readonly object gate = new();
    private SafeFileHandle? handle;
    private Task? verification;
    private bool disposed;

    public async ValueTask ReadExactlyAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (verify is not null)
            await Verified().WaitAsync(cancellationToken);
        var file = Handle();
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await RandomAccess.ReadAsync(file, buffer[read..], offset + read, cancellationToken);
            if (n == 0)
                throw new EndOfStreamException("SVOD hash cache was truncated.");
            read += n;
        }
    }

    /// <summary>
    /// The first reader starts verification and every later reader shares its result, independent of any one
    /// reader's cancellation. A damaged index stays failed until the server restarts and rebuilds it; any
    /// other failure, such as a transient I/O error, is retried by the next read.
    /// </summary>
    private Task Verified()
    {
        lock (gate)
        {
            if (verification is { IsFaulted: true } failed && failed.Exception!.InnerException is not InvalidDataException)
                verification = null;
            return verification ??= Task.Run(verify!);
        }
    }

    private SafeFileHandle Handle()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return handle ??= File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, FileOptions.Asynchronous | FileOptions.RandomAccess);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            handle?.Dispose();
            handle = null;
        }
    }
}

/// <summary>
/// One SVOD data part: its bytes interleave hash tables (from the index file) with payload blocks
/// (straight from the source partition).
/// </summary>
internal sealed class SvodPart(string name, VirtualFile source, SvodIndexFile index,
    long indexOffset, long sourceStart, long length) : VirtualFile(name, source.LastModified)
{
    private const int GroupStride = Svod.BlockSize + Svod.GroupBytes;

    public override long Length => length;

    public override async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        cancellationToken.ThrowIfCancellationRequested();
        if (offset >= Length || buffer.IsEmpty)
            return 0;
        int wanted = (int)Math.Min(buffer.Length, Length - offset);
        int done = 0;
        while (done < wanted)
        {
            var (fromIndex, at, count) = Locate(offset + done, wanted - done);
            var target = buffer.Slice(done, count);
            if (fromIndex)
                await index.ReadExactlyAsync(at, target, cancellationToken);
            else
                await source.ReadExactlyAsync(at, target, cancellationToken);
            done += count;
        }
        return done;
    }

    /// <summary>
    /// Maps a position in this part to the backing store: the part's master table, then repeating
    /// (group hash table, group payload) pairs. The result never crosses a table/payload boundary.
    /// </summary>
    private (bool FromIndex, long Offset, int Count) Locate(long position, int remaining)
    {
        if (position < Svod.BlockSize)
            return (true, indexOffset + position, (int)Math.Min(remaining, Svod.BlockSize - position));
        long relative = position - Svod.BlockSize;
        long group = relative / GroupStride;
        int inGroup = (int)(relative % GroupStride);
        if (inGroup < Svod.BlockSize)
            return (true, indexOffset + Svod.BlockSize + group * Svod.BlockSize + inGroup,
                Math.Min(remaining, Svod.BlockSize - inGroup));
        return (false, sourceStart + group * Svod.GroupBytes + inGroup - Svod.BlockSize,
            Math.Min(remaining, GroupStride - inGroup));
    }
}
