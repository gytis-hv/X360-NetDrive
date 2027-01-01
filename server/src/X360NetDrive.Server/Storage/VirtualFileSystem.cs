using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace X360NetDrive.Server.Storage;

public abstract class VirtualNode(string name, DateTimeOffset lastModified)
{
    public string Name { get; } = name;
    public DateTimeOffset LastModified { get; } = lastModified;

    internal static void ValidateName(string name, string parameter)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." ||
            name.IndexOfAny(['/', '\\', '\0']) >= 0)
            throw new ArgumentException("Invalid virtual file name.", parameter);
    }
}

public sealed class VirtualDirectory(string name, DateTimeOffset lastModified)
    : VirtualNode(name, lastModified)
{
    private readonly List<VirtualNode> children = [];
    private readonly Dictionary<string, VirtualNode> byName = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<VirtualNode> Children => children;

    public void Add(VirtualNode node)
    {
        ValidateName(node.Name, nameof(node));
        if (!byName.TryAdd(node.Name, node))
            throw new InvalidDataException($"Duplicate virtual file name: {node.Name}");
        children.Add(node);
    }

    public VirtualNode? Find(string path)
    {
        VirtualNode current = this;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or ".." || part.Contains('\\') || part.Contains('\0'))
                return null;
            if (current is not VirtualDirectory directory || !directory.byName.TryGetValue(part, out var next))
                return null;
            current = next;
        }
        return current;
    }
}

public abstract class VirtualFile(string name, DateTimeOffset lastModified)
    : VirtualNode(name, lastModified)
{
    public abstract long Length { get; }
    public abstract ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default);

    public async ValueTask ReadExactlyAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (!buffer.IsEmpty)
        {
            var read = await ReadAsync(offset, buffer, cancellationToken);
            if (read == 0)
                throw new EndOfStreamException($"Unexpected end of virtual file {Name}.");
            offset += read;
            buffer = buffer[read..];
        }
    }
}

/// <summary>
/// A file on local storage. It is opened when created, which proves it is readable. A caller that
/// will not read it soon can <see cref="Release"/> the handle; the next read opens the file again
/// and refuses it if its size or timestamp changed in the meantime.
/// </summary>
public sealed class LocalVirtualFile : VirtualFile, IDisposable
{
    private readonly object gate = new();
    private readonly FileOptions options;
    private SafeFileHandle? handle;
    private bool disposed;
    public override long Length { get; }
    public string SourcePath { get; }

    public LocalVirtualFile(string path, bool sequentialScan = false)
        : base(Path.GetFileName(path), File.GetLastWriteTimeUtc(path))
    {
        SourcePath = Path.GetFullPath(path);
        options = FileOptions.Asynchronous | (sequentialScan ? FileOptions.SequentialScan : FileOptions.RandomAccess);
        handle = Open();
        Length = RandomAccess.GetLength(handle);
    }

    /// <summary>Closes the handle until the next read, so a large library does not hold every file open.</summary>
    public void Release()
    {
        lock (gate)
        {
            handle?.Dispose();
            handle = null;
        }
    }

    public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset >= Length || buffer.IsEmpty)
            return ValueTask.FromResult(0);
        return ReadCountedAsync(Handle(), buffer[..(int)Math.Min(buffer.Length, Length - offset)], offset, cancellationToken);
    }

    private async ValueTask<int> ReadCountedAsync(SafeFileHandle file, Memory<byte> buffer, long offset,
        CancellationToken cancellationToken)
    {
        var tracer = SourceIo.Tracer;
        long started = tracer is null ? 0 : Stopwatch.GetTimestamp();
        int read = await RandomAccess.ReadAsync(file, buffer, offset, cancellationToken);
        SourceIo.Read(read);
        tracer?.Record(SourcePath, offset, read, Stopwatch.GetElapsedTime(started));
        return read;
    }

    private SafeFileHandle Open()
    {
        SourceIo.Opened();
        return File.OpenHandle(SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, options);
    }

    private SafeFileHandle Handle()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (handle is not null)
                return handle;
            var reopened = Open();
            if (RandomAccess.GetLength(reopened) != Length ||
                File.GetLastWriteTimeUtc(reopened) != LastModified.UtcDateTime)
            {
                reopened.Dispose();
                throw new IOException($"Source file changed after it was indexed; restart the server: {SourcePath}");
            }
            return handle = reopened;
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

public sealed class SliceVirtualFile : VirtualFile
{
    private readonly VirtualFile source;
    private readonly long start;
    public override long Length { get; }

    /// <summary>Where the slice begins in its source.</summary>
    internal long Start => start;

    public SliceVirtualFile(string name, VirtualFile source, long start, long length)
        : base(name, source.LastModified)
    {
        if (start < 0 || length < 0 || start > source.Length || length > source.Length - start)
            throw new ArgumentOutOfRangeException(nameof(start), "Slice lies outside the source file.");
        this.source = source;
        this.start = start;
        Length = length;
    }

    public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset >= Length || buffer.IsEmpty)
            return ValueTask.FromResult(0);
        return source.ReadAsync(checked(start + offset), buffer[..(int)Math.Min(buffer.Length, Length - offset)], cancellationToken);
    }
}

public sealed class MemoryVirtualFile(string name, ReadOnlyMemory<byte> data, DateTimeOffset lastModified)
    : VirtualFile(name, lastModified)
{
    public override long Length => data.Length;

    public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var count = offset >= Length ? 0 : (int)Math.Min(buffer.Length, Length - offset);
        if (count > 0)
            data.Span.Slice((int)offset, count).CopyTo(buffer.Span);
        return ValueTask.FromResult(count);
    }
}
