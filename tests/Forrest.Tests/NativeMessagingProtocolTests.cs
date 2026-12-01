using System.Buffers.Binary;
using System.Text;
using Forrest.Core.Ipc;

namespace Forrest.Tests;

public sealed class NativeMessagingProtocolTests
{
    [Fact]
    public async Task WriteAndReadMessageAsync_RoundTripsUtf8MultiByteAndMultipleFrames()
    {
        using var stream = new MemoryStream();
        const string msg1 = """{"command":"ping","label":"Forrest 🌲 文件"}""";
        const string msg2 = """{"command":"interceptDownload","url":"https://example.com/résumé.pdf"}""";

        await NativeMessagingProtocol.WriteMessageAsync(stream, msg1);
        await NativeMessagingProtocol.WriteMessageAsync(stream, msg2);

        stream.Position = 0;

        string? read1 = await NativeMessagingProtocol.ReadMessageAsync(stream);
        string? read2 = await NativeMessagingProtocol.ReadMessageAsync(stream);
        string? eof = await NativeMessagingProtocol.ReadMessageAsync(stream);

        Assert.Equal(msg1, read1);
        Assert.Equal(msg2, read2);
        Assert.Null(eof);
    }

    [Fact]
    public async Task ReadMessageAsync_EmptyStreamReturnsNull_PartialHeaderThrowsEndOfStream()
    {
        using var empty = new MemoryStream();
        Assert.Null(await NativeMessagingProtocol.ReadMessageAsync(empty));

        using var partialHeader = new MemoryStream([0x04, 0x00]);
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            NativeMessagingProtocol.ReadMessageAsync(partialHeader));
    }

    [Fact]
    public async Task ReadMessageAsync_RejectsZeroAndOver4MbLengths()
    {
        using var zeroFrame = new MemoryStream([0x00, 0x00, 0x00, 0x00]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeMessagingProtocol.ReadMessageAsync(zeroFrame));

        byte[] overCapHeader = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(
            overCapHeader,
            (uint)NativeMessagingProtocol.MaxMessageBytes + 1);

        using var overCapFrame = new MemoryStream(overCapHeader);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeMessagingProtocol.ReadMessageAsync(overCapFrame));
    }

    [Fact]
    public async Task WriteMessageAsync_RejectsPayloadsExceeding4MbCap()
    {
        // Multi-byte UTF-8 character pushes byte count over 4 MB cleanly
        string oversized = new('é', (NativeMessagingProtocol.MaxMessageBytes / 2) + 1);
        Assert.True(Encoding.UTF8.GetByteCount(oversized) > NativeMessagingProtocol.MaxMessageBytes);

        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeMessagingProtocol.WriteMessageAsync(stream, oversized));
    }
}
