using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Rift.Core.Operations;

namespace Rift.Core.Link;

/// <summary>
/// Simple length-prefixed JSON framing + chunked raw byte streaming over TLS streams.
/// </summary>
internal static class LinkFraming
{
    private const int MaxControlFrameBytes = 4 * 1024 * 1024;
    public const int StreamChunkBytes = 256 * 1024;

    public static async Task WriteFrameAsync<T>(Stream stream, T value, JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        if (payload.Length > MaxControlFrameBytes)
            throw new InvalidOperationException($"Control frame exceeds {MaxControlFrameBytes} bytes.");

        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<T?> ReadFrameAsync<T>(Stream stream, JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadExactOrEofAsync(stream, header, ct).ConfigureAwait(false))
            return default;

        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > MaxControlFrameBytes)
            throw new InvalidDataException($"Invalid frame length: {length}");

        var payload = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            await stream.ReadExactlyAsync(payload.AsMemory(0, length), ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize(payload.AsSpan(0, length), typeInfo);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    public static async Task CopyBytesAsync(
        Stream source,
        Stream destination,
        long totalBytes,
        Action<long>? onBytesCopied = null,
        PauseToken pause = default,
        CancellationToken ct = default)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(StreamChunkBytes);
        try
        {
            long remaining = totalBytes;
            while (remaining > 0)
            {
                await pause.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = await source.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException("Connection closed before all bytes were transferred.");
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                remaining -= read;
                onBytesCopied?.Invoke(read);
            }
            await destination.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (offset == 0)
                    return false;
                throw new EndOfStreamException("Unexpected EOF mid-frame.");
            }
            offset += read;
        }
        return true;
    }
}
