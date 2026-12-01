using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Forrest.Core.Ipc;

namespace Forrest.NativeHost;

/// <summary>
/// Bridges browser Native Messaging stdio JSON frames to the Forrest desktop Named Pipe IPC server.
/// </summary>
public sealed class NativeHostBridge
{
    public const string HostVersion = "1.0.0";

    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Func<IpcEnvelope, TimeSpan, CancellationToken, Task<IpcEnvelope>> _sendIpcAsync;
    private readonly Func<CancellationToken, Task<bool>>? _launchDesktopAsync;
    private readonly TimeSpan _autoLaunchTimeout;
    private readonly TextWriter _errorLog;

    public NativeHostBridge(
        Stream input,
        Stream output,
        Func<IpcEnvelope, CancellationToken, Task<IpcEnvelope>> sendIpcAsync,
        Func<CancellationToken, Task<bool>>? launchDesktopAsync = null,
        TimeSpan? autoLaunchTimeout = null,
        TextWriter? errorLog = null)
        : this(
            input,
            output,
            (envelope, _, ct) => sendIpcAsync(envelope, ct),
            launchDesktopAsync,
            autoLaunchTimeout,
            errorLog)
    {
        ArgumentNullException.ThrowIfNull(sendIpcAsync);
    }

    public NativeHostBridge(
        Stream input,
        Stream output,
        NamedPipeIpcClient ipcClient,
        Func<CancellationToken, Task<bool>>? launchDesktopAsync = null,
        TimeSpan? autoLaunchTimeout = null,
        TextWriter? errorLog = null)
        : this(
            input,
            output,
            (envelope, timeout, ct) => (ipcClient ?? throw new ArgumentNullException(nameof(ipcClient))).SendAsync(envelope, timeout, ct),
            launchDesktopAsync,
            autoLaunchTimeout,
            errorLog)
    {
    }

    internal NativeHostBridge(
        Stream input,
        Stream output,
        Func<IpcEnvelope, TimeSpan, CancellationToken, Task<IpcEnvelope>> sendIpcAsync,
        Func<CancellationToken, Task<bool>>? launchDesktopAsync = null,
        TimeSpan? autoLaunchTimeout = null,
        TextWriter? errorLog = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _sendIpcAsync = sendIpcAsync ?? throw new ArgumentNullException(nameof(sendIpcAsync));
        _launchDesktopAsync = launchDesktopAsync;
        _autoLaunchTimeout = autoLaunchTimeout ?? TimeSpan.FromSeconds(8);
        _errorLog = errorLog ?? Console.Error;
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            string? rawJson = await NativeMessagingProtocol.ReadMessageAsync(_input, ct).ConfigureAwait(false);
            if (rawJson is null)
            {
                break;
            }

            NativeHostResponse response = await ProcessRawMessageAsync(rawJson, ct).ConfigureAwait(false);
            string responseJson = JsonSerializer.Serialize(response, ResponseJsonOptions);
            await NativeMessagingProtocol.WriteMessageAsync(_output, responseJson, ct).ConfigureAwait(false);
        }
    }

    public async Task<NativeHostResponse> ProcessRawMessageAsync(string rawJson, CancellationToken ct = default)
    {
        NativeHostRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<NativeHostRequest>(rawJson, RequestJsonOptions);
        }
        catch (JsonException ex)
        {
            await LogErrorAsync($"Malformed Native Messaging JSON: {ex.Message}").ConfigureAwait(false);
            return NativeHostResponse.Failure("Invalid JSON payload.");
        }

        if (request is null)
        {
            return NativeHostResponse.Failure("Empty request payload.");
        }

        string? command = !string.IsNullOrWhiteSpace(request.Command)
            ? request.Command
            : request.Type;

        if (string.IsNullOrWhiteSpace(command))
        {
            return NativeHostResponse.Failure("Missing command field.", request.RequestId);
        }

        try
        {
            return command.Trim().ToLowerInvariant() switch
            {
                "ping" => await HandlePingAsync(request.RequestId, ct).ConfigureAwait(false),
                "interceptdownload" => await HandleInterceptDownloadAsync(request, ct).ConfigureAwait(false),
                "addbatchdownloads" => await HandleAddBatchDownloadsAsync(request, ct).ConfigureAwait(false),
                "downloadmediastream" => await HandleDownloadMediaStreamAsync(request, ct).ConfigureAwait(false),
                _ => NativeHostResponse.Failure($"Unsupported command '{command}'.", request.RequestId)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await LogErrorAsync($"Unhandled error handling '{command}': {ex.Message}").ConfigureAwait(false);
            return NativeHostResponse.Failure(ex.Message, request.RequestId);
        }
    }

    private async Task<NativeHostResponse> HandlePingAsync(string? requestId, CancellationToken ct)
    {
        try
        {
            IpcEnvelope reply = await _sendIpcAsync(
                IpcEnvelope.Create(IpcMessageType.Ping),
                TimeSpan.FromMilliseconds(450),
                ct).ConfigureAwait(false);

            bool running = reply.Type == IpcMessageType.Pong;
            return new NativeHostResponse
            {
                Ok = true,
                RequestId = requestId,
                DesktopRunning = running,
                Version = HostVersion
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new NativeHostResponse
            {
                Ok = true,
                RequestId = requestId,
                DesktopRunning = false,
                Version = HostVersion
            };
        }
    }

    private async Task<NativeHostResponse> HandleInterceptDownloadAsync(NativeHostRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Url))
        {
            return NativeHostResponse.Failure("Missing required 'url' for interceptDownload.", req.RequestId);
        }

        var payload = new AddDownloadPayload
        {
            Url = req.Url.Trim(),
            FileName = string.IsNullOrWhiteSpace(req.FileName) ? null : req.FileName.Trim(),
            Referer = string.IsNullOrWhiteSpace(req.Referer) ? null : req.Referer.Trim(),
            Cookies = ParseCookies(req.Cookies),
            Headers = MergeHeaders(req.CustomHeaders, req.Headers, referer: null, userAgent: null, cookies: null),
            UserAgent = string.IsNullOrWhiteSpace(req.UserAgent) ? null : req.UserAgent.Trim(),
            Description = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim(),
            AutoStart = req.AutoStart ?? true
        };

        return await ForwardWithAutoLaunchAsync(
            IpcEnvelope.Create(IpcMessageType.AddDownload, payload),
            req.RequestId,
            ct).ConfigureAwait(false);
    }

    private async Task<NativeHostResponse> HandleAddBatchDownloadsAsync(NativeHostRequest req, CancellationToken ct)
    {
        bool autoStart = req.AutoStart ?? true;
        IReadOnlyDictionary<string, string>? cookies = ParseCookies(req.Cookies);
        IReadOnlyDictionary<string, string>? headers = MergeHeaders(req.CustomHeaders, req.Headers, referer: null, userAgent: null, cookies: null);
        string? referer = string.IsNullOrWhiteSpace(req.Referer) ? null : req.Referer.Trim();
        string? ua = string.IsNullOrWhiteSpace(req.UserAgent) ? null : req.UserAgent.Trim();

        var items = new List<AddDownloadPayload>();
        if (req.Items is { Count: > 0 })
        {
            foreach (NativeHostBatchItem item in req.Items)
            {
                if (string.IsNullOrWhiteSpace(item.Url)) continue;
                items.Add(new AddDownloadPayload
                {
                    Url = item.Url.Trim(),
                    FileName = string.IsNullOrWhiteSpace(item.FileName) ? null : item.FileName.Trim(),
                    Referer = string.IsNullOrWhiteSpace(item.Referer) ? referer : item.Referer.Trim(),
                    Cookies = ParseCookies(item.Cookies) ?? cookies,
                    Headers = MergeHeaders(item.CustomHeaders, item.Headers, null, null, null) ?? headers,
                    UserAgent = string.IsNullOrWhiteSpace(item.UserAgent) ? ua : item.UserAgent.Trim(),
                    AutoStart = item.AutoStart ?? autoStart
                });
            }
        }
        else if (req.Urls is { Count: > 0 })
        {
            foreach (string rawUrl in req.Urls)
            {
                if (string.IsNullOrWhiteSpace(rawUrl)) continue;
                items.Add(new AddDownloadPayload
                {
                    Url = rawUrl.Trim(),
                    Referer = referer,
                    Cookies = cookies,
                    Headers = headers,
                    UserAgent = ua,
                    AutoStart = autoStart
                });
            }
        }

        if (items.Count == 0)
        {
            return NativeHostResponse.Failure("No valid URLs supplied for addBatchDownloads.", req.RequestId);
        }

        var payload = new AddBatchDownloadsPayload
        {
            Items = items,
            AutoStart = autoStart
        };

        return await ForwardWithAutoLaunchAsync(
            IpcEnvelope.Create(IpcMessageType.AddBatchDownloads, payload),
            req.RequestId,
            ct).ConfigureAwait(false);
    }

    private async Task<NativeHostResponse> HandleDownloadMediaStreamAsync(NativeHostRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.StreamUrl))
        {
            return NativeHostResponse.Failure("Missing required 'streamUrl' for downloadMediaStream.", req.RequestId);
        }

        string pageUrl = string.IsNullOrWhiteSpace(req.PageUrl) ? req.StreamUrl.Trim() : req.PageUrl.Trim();
        string? title = !string.IsNullOrWhiteSpace(req.PageTitle) ? req.PageTitle.Trim()
            : (!string.IsNullOrWhiteSpace(req.Title) ? req.Title.Trim() : null);

        var payload = new MediaStreamDetectedPayload
        {
            PageUrl = pageUrl,
            Title = title,
            StreamUrl = req.StreamUrl.Trim(),
            MimeType = string.IsNullOrWhiteSpace(req.MimeType) ? null : req.MimeType.Trim(),
            Headers = MergeHeaders(req.CustomHeaders, req.Headers, req.Referer, req.UserAgent, req.Cookies)
        };

        return await ForwardWithAutoLaunchAsync(
            IpcEnvelope.Create(IpcMessageType.MediaStreamDetected, payload),
            req.RequestId,
            ct).ConfigureAwait(false);
    }

    private async Task<NativeHostResponse> ForwardWithAutoLaunchAsync(
        IpcEnvelope envelope,
        string? requestId,
        CancellationToken ct)
    {
        try
        {
            IpcEnvelope reply = await _sendIpcAsync(envelope, TimeSpan.FromMilliseconds(600), ct).ConfigureAwait(false);
            return MapIpcReply(reply, requestId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception initialEx)
        {
            if (_launchDesktopAsync is null)
            {
                return NativeHostResponse.Failure(
                    $"Desktop application is not reachable: {initialEx.Message}",
                    requestId);
            }

            await LogErrorAsync($"IPC pipe unreachable ({initialEx.Message}); attempting auto-launch of Forrest.App.").ConfigureAwait(false);

            bool launched = await _launchDesktopAsync(ct).ConfigureAwait(false);
            if (!launched)
            {
                return NativeHostResponse.Failure(
                    "Forrest Download Manager desktop application could not be launched.",
                    requestId);
            }

            bool ready = await WaitForDesktopReadyAsync(ct).ConfigureAwait(false);
            if (!ready)
            {
                return NativeHostResponse.Failure(
                    "Timed out waiting for Forrest Download Manager IPC server after auto-launch.",
                    requestId);
            }

            IpcEnvelope retryReply = await _sendIpcAsync(envelope, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            return MapIpcReply(retryReply, requestId);
        }
    }

    private async Task<bool> WaitForDesktopReadyAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < _autoLaunchTimeout)
        {
            ct.ThrowIfCancellationRequested();

            TimeSpan remaining = _autoLaunchTimeout - sw.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            TimeSpan probeTimeout = remaining < TimeSpan.FromMilliseconds(350)
                ? remaining
                : TimeSpan.FromMilliseconds(350);

            try
            {
                IpcEnvelope pong = await _sendIpcAsync(
                    IpcEnvelope.Create(IpcMessageType.Ping),
                    probeTimeout,
                    ct).ConfigureAwait(false);

                if (pong.Type == IpcMessageType.Pong)
                {
                    return true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Desktop IPC server still initializing; retry briefly
            }

            TimeSpan remainingAfterProbe = _autoLaunchTimeout - sw.Elapsed;
            if (remainingAfterProbe <= TimeSpan.Zero)
            {
                break;
            }

            TimeSpan delay = remainingAfterProbe < TimeSpan.FromMilliseconds(150)
                ? remainingAfterProbe
                : TimeSpan.FromMilliseconds(150);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }

        return false;
    }

    private static NativeHostResponse MapIpcReply(IpcEnvelope reply, string? requestId)
    {
        IpcAckPayload? ack = reply.DeserializePayload<IpcAckPayload>();
        if (reply.Type == IpcMessageType.Error)
        {
            return new NativeHostResponse
            {
                Ok = false,
                RequestId = requestId,
                Error = ack?.Message ?? "Desktop IPC server reported an error."
            };
        }

        if (ack is not null)
        {
            return new NativeHostResponse
            {
                Ok = ack.Success,
                RequestId = requestId,
                Message = ack.Success ? ack.Message : null,
                Error = ack.Success ? null : (ack.Message ?? "Desktop request was rejected."),
                DownloadId = ack.DownloadId
            };
        }

        return new NativeHostResponse
        {
            Ok = true,
            RequestId = requestId
        };
    }

    private static IReadOnlyDictionary<string, string>? ParseCookies(JsonElement? cookiesEl)
    {
        if (cookiesEl is null || cookiesEl.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        JsonElement el = cookiesEl.Value;
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in el.EnumerateObject())
            {
                if (!string.IsNullOrWhiteSpace(prop.Name))
                {
                    dict[prop.Name.Trim()] = prop.Value.ValueKind == JsonValueKind.String
                        ? (prop.Value.GetString() ?? string.Empty)
                        : prop.Value.ToString();
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            string? raw = el.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                foreach (string pair in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    int idx = pair.IndexOf('=');
                    if (idx > 0)
                    {
                        string key = pair[..idx].Trim();
                        string val = pair[(idx + 1)..].Trim();
                        if (!string.IsNullOrEmpty(key))
                        {
                            dict[key] = val;
                        }
                    }
                }
            }
        }

        return dict.Count > 0 ? dict : null;
    }

    private static IReadOnlyDictionary<string, string>? MergeHeaders(
        IReadOnlyDictionary<string, string>? customHeaders,
        IReadOnlyDictionary<string, string>? headers,
        string? referer,
        string? userAgent,
        JsonElement? cookies)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (headers is not null)
        {
            foreach ((string k, string v) in headers)
            {
                if (!string.IsNullOrWhiteSpace(k)) merged[k.Trim()] = v;
            }
        }

        if (customHeaders is not null)
        {
            foreach ((string k, string v) in customHeaders)
            {
                if (!string.IsNullOrWhiteSpace(k)) merged[k.Trim()] = v;
            }
        }

        if (!string.IsNullOrWhiteSpace(referer) && !merged.ContainsKey("Referer"))
        {
            merged["Referer"] = referer.Trim();
        }

        if (!string.IsNullOrWhiteSpace(userAgent) && !merged.ContainsKey("User-Agent"))
        {
            merged["User-Agent"] = userAgent.Trim();
        }

        IReadOnlyDictionary<string, string>? parsedCookies = ParseCookies(cookies);
        if (parsedCookies is { Count: > 0 } && !merged.ContainsKey("Cookie"))
        {
            merged["Cookie"] = string.Join("; ", parsedCookies.Select(kvp => $"{kvp.Key}={kvp.Value}"));
        }

        return merged.Count > 0 ? merged : null;
    }

    private Task LogErrorAsync(string message) =>
        _errorLog.WriteLineAsync($"[Forrest.NativeHost] {message}");
}

public sealed record NativeHostRequest
{
    public string? Command { get; init; }
    public string? Type { get; init; }
    public string? RequestId { get; init; }
    public string? Url { get; init; }
    public string? FileName { get; init; }
    public string? Referer { get; init; }
    public JsonElement? Cookies { get; init; }
    public string? UserAgent { get; init; }
    public string? Description { get; init; }
    public IReadOnlyDictionary<string, string>? CustomHeaders { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public bool? AutoStart { get; init; }
    public IReadOnlyList<string>? Urls { get; init; }
    public IReadOnlyList<NativeHostBatchItem>? Items { get; init; }
    public string? PageUrl { get; init; }
    public string? PageTitle { get; init; }
    public string? Title { get; init; }
    public string? StreamUrl { get; init; }
    public string? MimeType { get; init; }
}

public sealed record NativeHostBatchItem
{
    public string? Url { get; init; }
    public string? FileName { get; init; }
    public string? Referer { get; init; }
    public JsonElement? Cookies { get; init; }
    public string? UserAgent { get; init; }
    public IReadOnlyDictionary<string, string>? CustomHeaders { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public bool? AutoStart { get; init; }
}

public sealed record NativeHostResponse
{
    public bool Ok { get; init; }
    public string? RequestId { get; init; }
    public bool? DesktopRunning { get; init; }
    public string? Version { get; init; }
    public string? Message { get; init; }
    public string? Error { get; init; }
    public Guid? DownloadId { get; init; }

    public static NativeHostResponse Failure(string error, string? requestId = null) => new()
    {
        Ok = false,
        RequestId = requestId,
        Error = error
    };
}
