using System.Collections.Concurrent;
using System.Text.Json;
using Forrest.Core.Ipc;
using Forrest.NativeHost;

namespace Forrest.Tests;

public sealed class NativeHostBridgeTests
{
    [Fact]
    public async Task NativeHostBridge_ForwardsAllCommandsOverNamedPipe_AndReturnsFramedJson()
    {
        string pipeName = $"ForrestDM.NativeHostTest.{Guid.NewGuid():N}";
        var received = new ConcurrentQueue<IpcEnvelope>();
        Guid createdDownloadId = Guid.NewGuid();

        await using var server = new NamedPipeIpcServer((req, _) =>
        {
            received.Enqueue(req);
            return req.Type switch
            {
                IpcMessageType.Ping => Task.FromResult(IpcEnvelope.Create(IpcMessageType.Pong)),
                IpcMessageType.AddDownload => Task.FromResult(IpcEnvelope.Create(
                    IpcMessageType.Ack,
                    new IpcAckPayload(true, "Queued single download", createdDownloadId))),
                IpcMessageType.AddBatchDownloads => Task.FromResult(IpcEnvelope.Create(
                    IpcMessageType.Ack,
                    new IpcAckPayload(true, "Queued batch downloads"))),
                IpcMessageType.MediaStreamDetected => Task.FromResult(IpcEnvelope.Create(
                    IpcMessageType.Ack,
                    new IpcAckPayload(true, "Captured media stream"))),
                _ => Task.FromResult(IpcEnvelope.Create(
                    IpcMessageType.Error,
                    new IpcAckPayload(false, "Unsupported")))
            };
        }, pipeName);

        server.Start();

        using var inputStream = new MemoryStream();
        using var outputStream = new MemoryStream();
        using var errorLog = new StringWriter();

        await NativeMessagingProtocol.WriteMessageAsync(inputStream, """{"command":"ping","requestId":"r1"}""");
        await NativeMessagingProtocol.WriteMessageAsync(inputStream, """
            {
              "command": "interceptDownload",
              "requestId": "r2",
              "url": "https://cdn.example.com/release.zip",
              "fileName": "release.zip",
              "referer": "https://example.com/downloads",
              "cookies": { "session": "xyz" },
              "userAgent": "ForrestExt/1.0",
              "customHeaders": { "X-Token": "secret" },
              "autoStart": true
            }
            """);
        await NativeMessagingProtocol.WriteMessageAsync(inputStream, """
            {
              "command": "addBatchDownloads",
              "requestId": "r3",
              "urls": ["https://example.com/part1.rar", "https://example.com/part2.rar"],
              "referer": "https://example.com/gallery",
              "cookies": "auth=ok",
              "userAgent": "ForrestExt/1.0"
            }
            """);
        await NativeMessagingProtocol.WriteMessageAsync(inputStream, """
            {
              "command": "downloadMediaStream",
              "requestId": "r4",
              "pageUrl": "https://video.example.com/watch?v=9",
              "pageTitle": "Live Concert",
              "streamUrl": "https://video.example.com/hls/master.m3u8",
              "mimeType": "application/vnd.apple.mpegurl",
              "referer": "https://video.example.com/",
              "cookies": { "play": "yes" },
              "userAgent": "ForrestExt/1.0",
              "customHeaders": { "Origin": "https://video.example.com" }
            }
            """);

        inputStream.Position = 0;

        var bridge = new NativeHostBridge(
            inputStream,
            outputStream,
            new NamedPipeIpcClient(pipeName),
            errorLog: errorLog);

        await bridge.RunAsync();

        outputStream.Position = 0;
        var responses = new List<JsonDocument>();
        while (await NativeMessagingProtocol.ReadMessageAsync(outputStream) is { } frame)
        {
            responses.Add(JsonDocument.Parse(frame));
        }

        try
        {
            Assert.Equal(4, responses.Count);

            JsonElement pingResp = responses[0].RootElement;
            Assert.True(pingResp.GetProperty("ok").GetBoolean());
            Assert.True(pingResp.GetProperty("desktopRunning").GetBoolean());
            Assert.Equal(NativeHostBridge.HostVersion, pingResp.GetProperty("version").GetString());

            JsonElement singleResp = responses[1].RootElement;
            Assert.True(singleResp.GetProperty("ok").GetBoolean());
            Assert.Equal(createdDownloadId.ToString(), singleResp.GetProperty("downloadId").GetString());

            JsonElement batchResp = responses[2].RootElement;
            Assert.True(batchResp.GetProperty("ok").GetBoolean());
            Assert.Equal("Queued batch downloads", batchResp.GetProperty("message").GetString());

            JsonElement mediaResp = responses[3].RootElement;
            Assert.True(mediaResp.GetProperty("ok").GetBoolean());
            Assert.Equal("Captured media stream", mediaResp.GetProperty("message").GetString());

            IpcEnvelope[] envelopes = received.ToArray();
            Assert.Equal(4, envelopes.Length);

            AddDownloadPayload? singlePayload = envelopes
                .Single(e => e.Type == IpcMessageType.AddDownload)
                .DeserializePayload<AddDownloadPayload>();
            Assert.NotNull(singlePayload);
            Assert.Equal("https://cdn.example.com/release.zip", singlePayload.Url);
            Assert.Equal("release.zip", singlePayload.FileName);
            Assert.Equal("xyz", singlePayload.Cookies?["session"]);
            Assert.Equal("secret", singlePayload.Headers?["X-Token"]);

            AddBatchDownloadsPayload? batchPayload = envelopes
                .Single(e => e.Type == IpcMessageType.AddBatchDownloads)
                .DeserializePayload<AddBatchDownloadsPayload>();
            Assert.NotNull(batchPayload);
            Assert.Equal(2, batchPayload.Items.Count);
            Assert.Equal("https://example.com/part1.rar", batchPayload.Items[0].Url);
            Assert.Equal("ok", batchPayload.Items[0].Cookies?["auth"]);

            MediaStreamDetectedPayload? mediaPayload = envelopes
                .Single(e => e.Type == IpcMessageType.MediaStreamDetected)
                .DeserializePayload<MediaStreamDetectedPayload>();
            Assert.NotNull(mediaPayload);
            Assert.Equal("Live Concert", mediaPayload.Title);
            Assert.Equal("https://video.example.com/hls/master.m3u8", mediaPayload.StreamUrl);
            Assert.Equal("https://video.example.com", mediaPayload.Headers?["Origin"]);
            Assert.Equal("https://video.example.com/", mediaPayload.Headers?["Referer"]);
            Assert.Equal("play=yes", mediaPayload.Headers?["Cookie"]);
        }
        finally
        {
            foreach (JsonDocument doc in responses)
            {
                doc.Dispose();
            }
        }
    }

    [Fact]
    public async Task NativeHostBridge_PingReportsOfflineWithoutLaunching_WhileInterceptDownloadAutoLaunchesDesktop()
    {
        string pipeName = $"ForrestDM.NativeHostLaunchTest.{Guid.NewGuid():N}";
        int launchCount = 0;
        AddDownloadPayload? delivered = null;

        await using var delayedServer = new NamedPipeIpcServer((req, _) =>
        {
            if (req.Type == IpcMessageType.Ping)
            {
                return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Pong));
            }

            if (req.Type == IpcMessageType.AddDownload)
            {
                delivered = req.DeserializePayload<AddDownloadPayload>();
                return Task.FromResult(IpcEnvelope.Create(
                    IpcMessageType.Ack,
                    new IpcAckPayload(true, "Launched and queued")));
            }

            return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Error));
        }, pipeName);

        using var inputStream = new MemoryStream();
        using var outputStream = new MemoryStream();
        using var errorLog = new StringWriter();

        await NativeMessagingProtocol.WriteMessageAsync(inputStream, """{"command":"ping"}""");
        await NativeMessagingProtocol.WriteMessageAsync(inputStream, """
            {
              "command": "interceptDownload",
              "url": "https://example.com/setup.msi",
              "fileName": "setup.msi"
            }
            """);
        inputStream.Position = 0;

        var bridge = new NativeHostBridge(
            inputStream,
            outputStream,
            new NamedPipeIpcClient(pipeName),
            launchDesktopAsync: _ =>
            {
                Interlocked.Increment(ref launchCount);
                delayedServer.Start();
                return Task.FromResult(true);
            },
            autoLaunchTimeout: TimeSpan.FromSeconds(4),
            errorLog: errorLog);

        await bridge.RunAsync();

        outputStream.Position = 0;
        string? pingFrame = await NativeMessagingProtocol.ReadMessageAsync(outputStream);
        string? interceptFrame = await NativeMessagingProtocol.ReadMessageAsync(outputStream);
        Assert.Null(await NativeMessagingProtocol.ReadMessageAsync(outputStream));

        using JsonDocument pingDoc = JsonDocument.Parse(pingFrame!);
        Assert.True(pingDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(pingDoc.RootElement.GetProperty("desktopRunning").GetBoolean());
        Assert.Equal("1.0.0", pingDoc.RootElement.GetProperty("version").GetString());

        using JsonDocument interceptDoc = JsonDocument.Parse(interceptFrame!);
        Assert.True(interceptDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(1, launchCount);
        Assert.NotNull(delivered);
        Assert.Equal("https://example.com/setup.msi", delivered.Url);
        Assert.Contains("auto-launch", errorLog.ToString(), StringComparison.OrdinalIgnoreCase);
    }
}
