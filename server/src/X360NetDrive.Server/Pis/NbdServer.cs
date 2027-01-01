using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Pis;

/// <summary>
/// Serves a read-only disk to the Linux kernel's network block device client: the transmission phase of
/// the NBD protocol, with no negotiation, because the handshake in <see cref="PiLink"/> replaces it.
/// </summary>
internal static class NbdServer
{
    private const uint RequestMagic = 0x25609513;
    private const uint ReplyMagic = 0x67446698;
    private const int RequestBytes = 28;
    private const int ReplyBytes = 16;
    private const ushort ReadCommand = 0;
    private const ushort WriteCommand = 1;
    private const ushort DisconnectCommand = 2;
    private const uint InputOutputError = 5;
    private const uint InvalidArgument = 22;
    private const int MaximumReadBytes = 32 * 1024 * 1024;
    /// <summary>Reads answered at once; the kernel queues several, and they may be answered in any order.</summary>
    private const int ConcurrentReads = 4;

    /// <summary>
    /// Answers the client's reads until it disconnects, the connection fails or <paramref name="cancellation"/>
    /// is signalled. The drive is <paramref name="driveBytes"/> long: the disk, then zeros.
    /// </summary>
    public static async Task ServeAsync(Stream client, VirtualFile disk, long driveBytes,
        Action<int> onRead, ILogger logger, CancellationToken cancellation)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var readers = new SemaphoreSlim(ConcurrentReads);
        using var writer = new SemaphoreSlim(1);
        Exception? failure = null;
        string? reportedReadFailure = null;
        var request = new byte[RequestBytes];
        try
        {
            while (true)
            {
                await client.ReadExactlyAsync(request, stopping.Token);
                if (BinaryPrimitives.ReadUInt32BigEndian(request) != RequestMagic)
                    throw new InvalidDataException("The Pi sent something that is not a block request.");
                ushort command = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(6));
                ulong handle = BinaryPrimitives.ReadUInt64BigEndian(request.AsSpan(8));
                ulong offset = BinaryPrimitives.ReadUInt64BigEndian(request.AsSpan(16));
                uint length = BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(24));
                if (command == DisconnectCommand)
                    return;
                if (command == WriteCommand)
                    throw new InvalidDataException("The Pi tried to write to the read-only drive.");
                await readers.WaitAsync(stopping.Token);
                _ = AnswerAsync(command, handle, offset, length);
            }
        }
        catch (OperationCanceledException) when (failure is not null)
        {
            // An answer could not be sent; that failure is the one to report.
        }
        finally
        {
            stopping.Cancel();
            for (int i = 0; i < ConcurrentReads; i++)
                await readers.WaitAsync(CancellationToken.None);
        }
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();

        async Task AnswerAsync(ushort command, ulong handle, ulong offset, uint length)
        {
            bool read = command == ReadCommand && length is > 0 and <= MaximumReadBytes &&
                offset <= (ulong)driveBytes && length <= (ulong)driveBytes - offset;
            var reply = ArrayPool<byte>.Shared.Rent(ReplyBytes + (read ? (int)length : 0));
            try
            {
                uint error = read ? 0 : InvalidArgument;
                if (read)
                {
                    try
                    {
                        await ReadDriveAsync(disk, (long)offset, reply.AsMemory(ReplyBytes, (int)length), stopping.Token);
                        onRead((int)length);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // A source that has gone away fails every read: say so once, not once for each block.
                        if (Interlocked.Exchange(ref reportedReadFailure, ex.Message) != ex.Message)
                            logger.LogWarning(ex, "Could not read {Length} bytes at {Offset} of the library disk; " +
                                "the Xbox is told of every such failure, the log only of the first.", length, offset);
                        error = InputOutputError;
                    }
                }
                BinaryPrimitives.WriteUInt32BigEndian(reply, ReplyMagic);
                BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(4), error);
                BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(8), handle);
                await writer.WaitAsync(stopping.Token);
                try
                {
                    await client.WriteAsync(reply.AsMemory(0, ReplyBytes + (error == 0 ? (int)length : 0)), stopping.Token);
                }
                finally
                {
                    writer.Release();
                }
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException)
                    Interlocked.CompareExchange(ref failure, ex, null);
                stopping.Cancel();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(reply);
                readers.Release();
            }
        }
    }

    /// <summary>Reads from the disk, and zeros from the padding after it.</summary>
    private static async ValueTask ReadDriveAsync(VirtualFile disk, long offset, Memory<byte> buffer, CancellationToken cancellation)
    {
        int fromDisk = (int)Math.Clamp(disk.Length - offset, 0, buffer.Length);
        if (fromDisk > 0)
            await disk.ReadExactlyAsync(offset, buffer[..fromDisk], cancellation);
        buffer[fromDisk..].Span.Clear();
    }
}
