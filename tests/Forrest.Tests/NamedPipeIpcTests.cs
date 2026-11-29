using System.Collections.Concurrent;
using Forrest.Core.Ipc;

namespace Forrest.Tests;

public sealed class NamedPipeIpcTests
{
    [Fact]
    public async Task NamedPipeIpcServerAndClient_RoundTripTypedEnvelopesConcurrently()
    {
        string pipeName = $"ForrestDM.Test.{Guid.NewGuid():N}";
        var received = new ConcurrentBag<IpcEnvelope>();

        await using var server = new NamedPipeIpcServer((req, _) =>
        {
            received.Add(req);
            return req.Type switch
            {
                IpcMessageType.Ping => Task.FromResult(IpcEnvelope.Create(IpcMessageType.Pong)),
                IpcMessageType.AddDownload => Task.FromResult(IpcEnvelope.Create(
                    IpcMessageType.Ack,
                    new IpcAckPayload(true, "Queued", Guid.NewGuid()))),
                IpcMessageType.MediaStreamDetected => Task.FromResult(IpcEnvelope.Create(
                    IpcMessageType.Ack,
                    new IpcAckPayload(true, "Stream registered"))),
                _ => Task.FromResult(IpcEnvelope.Create(IpcMessageType.Error, new IpcAckPayload(false, "Unknown")))
            };
        }, pipeName);

        server.Start();
        var client = new NamedPipeIpcClient(pipeName);

        IpcEnvelope pong = await client.SendAsync(IpcEnvelope.Create(IpcMessageType.Ping));
        Assert.Equal(IpcMessageType.Pong, pong.Type);

        var addPayload = new AddDownloadPayload
        {
            Url = "https://example.com/archive.zip",
            FileName = "archive.zip",
            Referer = "https://example.com/",
            Cookies = new Dictionary<string, string> { ["sid"] = "abc" },
            UserAgent = "ForrestExt/1.0",
            AutoStart = true
        };

        var streamPayload = new MediaStreamDetectedPayload
        {
            PageUrl = "https://video.example.com/watch?v=42",
            Title = "Demo Video",
            StreamUrl = "https://cdn.example.com/hls/master.m3u8",
            MimeType = "application/vnd.apple.mpegurl"
        };

        Task<IpcEnvelope> t1 = client.SendAsync(IpcEnvelope.Create(IpcMessageType.AddDownload, addPayload));
        Task<IpcEnvelope> t2 = client.SendAsync(IpcEnvelope.Create(IpcMessageType.MediaStreamDetected, streamPayload));

        IpcEnvelope[] responses = await Task.WhenAll(t1, t2);

        IpcAckPayload? ack1 = responses[0].DeserializePayload<IpcAckPayload>();
        IpcAckPayload? ack2 = responses[1].DeserializePayload<IpcAckPayload>();

        Assert.NotNull(ack1);
        Assert.True(ack1.Success);
        Assert.NotNull(ack1.DownloadId);

        Assert.NotNull(ack2);
        Assert.True(ack2.Success);
        Assert.Equal("Stream registered", ack2.Message);

        Assert.Equal(3, received.Count);
        AddDownloadPayload? roundTrippedAdd = received
            .First(e => e.Type == IpcMessageType.AddDownload)
            .DeserializePayload<AddDownloadPayload>();
        Assert.Equal("https://example.com/archive.zip", roundTrippedAdd?.Url);
        Assert.Equal("abc", roundTrippedAdd?.Cookies?["sid"]);

        MediaStreamDetectedPayload? roundTrippedStream = received
            .First(e => e.Type == IpcMessageType.MediaStreamDetected)
            .DeserializePayload<MediaStreamDetectedPayload>();
        Assert.Equal("Demo Video", roundTrippedStream?.Title);
    }
}
