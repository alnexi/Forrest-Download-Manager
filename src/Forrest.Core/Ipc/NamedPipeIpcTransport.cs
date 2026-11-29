using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Forrest.Core.Ipc;

internal static class IpcFraming
{
    public const int MaxFrameBytes = 4 * 1024 * 1024;

    public static string GetDefaultPipeName()
    {
        string rawId;
        if (OperatingSystem.IsWindows())
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            rawId = identity.User?.Value ?? Environment.UserName;
        }
        else
        {
            rawId = Environment.UserName;
        }

        string sanitized = new string(rawId.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        return $"ForrestDM.Ipc.{sanitized}";
    }

    public static async Task WriteEnvelopeAsync(Stream stream, IpcEnvelope envelope, CancellationToken ct)
    {
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, IpcEnvelope.JsonOptions);
        if (jsonBytes.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"IPC message exceeds maximum frame size of {MaxFrameBytes} bytes.");
        }

        byte[] lengthPrefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, jsonBytes.Length);

        await stream.WriteAsync(lengthPrefix, ct).ConfigureAwait(false);
        await stream.WriteAsync(jsonBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<IpcEnvelope?> ReadEnvelopeAsync(Stream stream, CancellationToken ct)
    {
        byte[] lengthPrefix = new byte[4];
        int headerRead = await ReadExactOrZeroAsync(stream, lengthPrefix, ct).ConfigureAwait(false);
        if (headerRead == 0)
        {
            return null;
        }

        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(lengthPrefix);
        if (payloadLength <= 0 || payloadLength > MaxFrameBytes)
        {
            throw new InvalidDataException($"Invalid IPC frame length: {payloadLength}.");
        }

        byte[] payloadBytes = new byte[payloadLength];
        await ReadExactAsync(stream, payloadBytes, ct).ConfigureAwait(false);

        return JsonSerializer.Deserialize<IpcEnvelope>(payloadBytes, IpcEnvelope.JsonOptions)
            ?? throw new InvalidDataException("Received null IPC envelope.");
    }

    private static async Task<int> ReadExactOrZeroAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (total == 0)
                {
                    return 0;
                }

                throw new EndOfStreamException("Unexpected EOF while reading IPC frame header.");
            }

            total += read;
        }

        return total;
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("Unexpected EOF while reading IPC frame payload.");
            }

            total += read;
        }
    }
}

/// <summary>
/// Concurrent length-prefixed JSON named-pipe server shared by Forrest.App and Forrest.NativeHost.
/// </summary>
public sealed class NamedPipeIpcServer : IAsyncDisposable, IDisposable
{
    private readonly Func<IpcEnvelope, CancellationToken, Task<IpcEnvelope>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptTask;
    private bool _disposed;

    public NamedPipeIpcServer(
        Func<IpcEnvelope, CancellationToken, Task<IpcEnvelope>> handler,
        string? pipeName = null)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        PipeName = string.IsNullOrWhiteSpace(pipeName) ? IpcFraming.GetDefaultPipeName() : pipeName;
    }

    public string PipeName { get; }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_acceptTask is not null)
        {
            return;
        }

        _acceptTask = Task.Run(AcceptLoopAsync, CancellationToken.None);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                NamedPipeServerStream connected = server;
                server = null;

                _ = Task.Run(() => HandleClientAsync(connected), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                if (_cts.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
        {
            try
            {
                while (!_cts.IsCancellationRequested && pipe.IsConnected)
                {
                    IpcEnvelope? request = await IpcFraming.ReadEnvelopeAsync(pipe, _cts.Token).ConfigureAwait(false);
                    if (request is null)
                    {
                        break;
                    }

                    IpcEnvelope response;
                    try
                    {
                        response = await _handler(request, _cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        response = IpcEnvelope.Create(IpcMessageType.Error, new IpcAckPayload(false, ex.Message));
                    }

                    await IpcFraming.WriteEnvelopeAsync(pipe, response, _cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown
            }
            catch (IOException)
            {
                // Client disconnected
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();

        // Nudge WaitForConnectionAsync if listening on Windows/Unix
        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore
            }
        }

        _cts.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

/// <summary>
/// Named-pipe IPC client for sending typed envelopes to a running ForrestDM instance.
/// </summary>
public sealed class NamedPipeIpcClient
{
    public string PipeName { get; }

    public NamedPipeIpcClient(string? pipeName = null)
    {
        PipeName = string.IsNullOrWhiteSpace(pipeName) ? IpcFraming.GetDefaultPipeName() : pipeName;
    }

    public async Task<IpcEnvelope> SendAsync(
        IpcEnvelope request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        int timeoutMs = (int)Math.Clamp((timeout ?? TimeSpan.FromSeconds(5)).TotalMilliseconds, 100, 60_000);
        await using var client = new NamedPipeClientStream(
            ".",
            PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        await client.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
        await IpcFraming.WriteEnvelopeAsync(client, request, cancellationToken).ConfigureAwait(false);

        IpcEnvelope? response = await IpcFraming.ReadEnvelopeAsync(client, cancellationToken).ConfigureAwait(false);
        return response ?? throw new EndOfStreamException("IPC server closed connection before sending a response.");
    }
}
