using System.Buffers.Binary;
using System.Text;

namespace Forrest.Core.Ipc;

/// <summary>
/// Reads and writes length-prefixed UTF-8 JSON frames using the browser Native Messaging stdio protocol.
/// </summary>
public static class NativeMessagingProtocol
{
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    public static async Task<string?> ReadMessageAsync(Stream input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        byte[] header = new byte[4];
        int headerBytesRead = 0;
        while (headerBytesRead < header.Length)
        {
            int read = await input
                .ReadAsync(header.AsMemory(headerBytesRead, header.Length - headerBytesRead), ct)
                .ConfigureAwait(false);
            if (read == 0)
            {
                if (headerBytesRead == 0)
                {
                    return null;
                }

                throw new EndOfStreamException("Unexpected end of stream while reading Native Messaging length prefix.");
            }

            headerBytesRead += read;
        }

        uint payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (payloadLength == 0 || payloadLength > MaxMessageBytes)
        {
            throw new InvalidDataException(
                $"Native Messaging payload length {payloadLength} is outside valid bounds (1..{MaxMessageBytes}).");
        }

        byte[] payload = new byte[payloadLength];
        await input.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(payload);
    }

    public static async Task WriteMessageAsync(Stream output, string json, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(json);

        byte[] payload = Encoding.UTF8.GetBytes(json);
        if (payload.Length > MaxMessageBytes)
        {
            throw new InvalidDataException(
                $"Native Messaging payload length {payload.Length} exceeds maximum cap of {MaxMessageBytes} bytes.");
        }

        byte[] frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);

        await output.WriteAsync(frame, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }
}
