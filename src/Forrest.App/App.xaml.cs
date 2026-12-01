using System.Runtime.InteropServices;
using Forrest.App.Services;
using Forrest.Core.Engine;
using Forrest.Core.Ipc;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Scheduling;
using Forrest.Core.Security;
using Forrest.Core.Services;
using Forrest.Core.Streaming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace Forrest.App;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private ServiceProvider? _services;
    private NamedPipeIpcServer? _ipcServer;
    private TrayIconService? _trayIcon;
    private ClipboardMonitorService? _clipboardMonitor;
    private DropTargetWindow? _dropTargetWindow;
    private bool _isDropTargetVisible;
    private MainWindow? _mainWindow;

    public App()
    {
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        string pipeName = GetDefaultPipeName();
        string mutexName = $"Local\\ForrestDM.SingleInstance.{SanitizeUserKey()}";

        _singleInstanceMutex = new Mutex(initiallyOwned: true, mutexName, out bool createdNew);
        if (!createdNew)
        {
            await ForwardLaunchToExistingInstanceAsync(pipeName, Environment.GetCommandLineArgs());
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Exit();
            return;
        }

        var sc = new ServiceCollection();
        ConfigureServices(sc);
        _services = sc.BuildServiceProvider();

        ForrestDatabase db = _services.GetRequiredService<ForrestDatabase>();
        await db.InitializeAsync();

        ThemeService themeService = _services.GetRequiredService<ThemeService>();
        await themeService.InitializeAsync();

        DownloadManager downloadManager = _services.GetRequiredService<DownloadManager>();
        await downloadManager.InitializeAsync();

        QueueSchedulerService scheduler = _services.GetRequiredService<QueueSchedulerService>();
        scheduler.Start();

        _mainWindow = new MainWindow(
            _services.GetRequiredService<IServiceProvider>(),
            downloadManager,
            scheduler,
            _services.GetRequiredService<ICategoryRepository>(),
            _services.GetRequiredService<IQueueRepository>(),
            _services.GetRequiredService<ISettingsRepository>(),
            _services.GetRequiredService<UrlProber>(),
            themeService);

        _mainWindow.Closed += OnMainWindowClosed;
        _mainWindow.ToggleDropTargetRequested += (_, _) => ToggleDropTargetWindow();
        _mainWindow.SettingsApplied += async (_, _) => await SyncClipboardMonitorAsync();
        _mainWindow.Activate();
        await _mainWindow.InitializeViewModelAsync();

        InitializeTrayAndDropTarget(themeService, downloadManager);
        await InitializeClipboardAndStartupOverlaysAsync();

        _ipcServer = new NamedPipeIpcServer(HandleIpcMessageAsync, pipeName);
        _ipcServer.Start();

        // If launched with an initial URL argument, open Add Download right away
        string? cliUrl = ExtractLaunchUrl(Environment.GetCommandLineArgs());
        if (!string.IsNullOrWhiteSpace(cliUrl))
        {
            await _mainWindow.OpenAddDownloadDialogAsync(initialUrl: cliUrl);
        }
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton(_ => new ForrestDatabase());
        services.AddSingleton<IDownloadRepository, SqliteDownloadRepository>();
        services.AddSingleton<ICategoryRepository, SqliteCategoryRepository>();
        services.AddSingleton<IQueueRepository, SqliteQueueRepository>();
        services.AddSingleton<ISettingsRepository, SqliteSettingsRepository>();
        services.AddSingleton<ISiteLoginRepository, SqliteSiteLoginRepository>();
        services.AddSingleton(_ => SecretProtectorFactory.CreateDefault());
        services.AddSingleton(sp => new UrlProber(
            sp.GetRequiredService<ISiteLoginRepository>(),
            sp.GetRequiredService<ISecretProtector>()));
        services.AddSingleton(sp => new DownloadManager(
            sp.GetRequiredService<ForrestDatabase>(),
            sp.GetRequiredService<IDownloadRepository>(),
            sp.GetRequiredService<ICategoryRepository>(),
            sp.GetRequiredService<IQueueRepository>(),
            sp.GetRequiredService<ISettingsRepository>(),
            ownsDatabase: false,
            siteLogins: sp.GetRequiredService<ISiteLoginRepository>(),
            secretProtector: sp.GetRequiredService<ISecretProtector>()));
        services.AddSingleton(sp => new QueueSchedulerService(
            sp.GetRequiredService<IQueueRepository>(),
            sp.GetRequiredService<IDownloadRepository>(),
            sp.GetRequiredService<DownloadManager>()));
        services.AddSingleton<StreamDownloadService>();
        services.AddSingleton(_ => new BrowserHostRegistrationService());
        services.AddSingleton<ThemeService>();
        services.AddTransient<ViewModels.SchedulerViewModel>();
        services.AddTransient<ViewModels.SiteGrabberViewModel>();
        services.AddTransient<ViewModels.SettingsViewModel>();
    }

    private Task<IpcEnvelope> HandleIpcMessageAsync(IpcEnvelope envelope, CancellationToken ct)
    {
        switch (envelope.Type)
        {
            case IpcMessageType.Ping:
                return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Pong));

            case IpcMessageType.ShowMainWindow:
                BringMainWindowToFront();
                return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Ack, new IpcAckPayload(true, "Activated")));

            case IpcMessageType.AddDownload:
            {
                AddDownloadPayload? payload = envelope.DeserializePayload<AddDownloadPayload>();
                if (payload is null || string.IsNullOrWhiteSpace(payload.Url))
                {
                    return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Error, new IpcAckPayload(false, "Missing URL")));
                }

                _clipboardMonitor?.SuppressNextUrl(payload.Url);
                BringMainWindowToFront();
                _mainWindow?.DispatcherQueue.TryEnqueue(async () =>
                {
                    try
                    {
                        var prefill = new DownloadRequestOptions
                        {
                            PreferredFileName = payload.FileName,
                            Referer = payload.Referer,
                            Cookies = payload.Cookies,
                            CustomHeaders = payload.Headers,
                            UserAgent = payload.UserAgent,
                            Description = payload.Description
                        };
                        await _mainWindow.OpenAddDownloadDialogAsync(payload.Url, prefill);
                    }
                    catch (Exception ex)
                    {
                        _mainWindow.ViewModel.ShowBanner($"Failed to handle browser download: {ex.Message}");
                    }
                });

                return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Ack, new IpcAckPayload(true, "Opened Add Download dialog")));
            }

            case IpcMessageType.AddBatchDownloads:
            {
                AddBatchDownloadsPayload? payload = envelope.DeserializePayload<AddBatchDownloadsPayload>();
                if (payload is null || payload.Items.Count == 0)
                {
                    return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Error, new IpcAckPayload(false, "No batch URLs provided")));
                }

                string[] validUrls = payload.Items
                    .Select(i => i.Url?.Trim())
                    .Where(u => !string.IsNullOrWhiteSpace(u))
                    .Select(u => u!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (validUrls.Length == 0)
                {
                    return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Error, new IpcAckPayload(false, "No valid URLs in batch")));
                }

                AddDownloadPayload first = payload.Items[0];
                var sharedOptions = new DownloadRequestOptions
                {
                    Referer = first.Referer,
                    Cookies = first.Cookies,
                    CustomHeaders = first.Headers,
                    UserAgent = first.UserAgent
                };

                BringMainWindowToFront();
                _mainWindow?.DispatcherQueue.TryEnqueue(async () =>
                {
                    try
                    {
                        await _mainWindow.OpenBatchDownloadDialogAsync(
                            string.Join(Environment.NewLine, validUrls),
                            preferClipboardTab: true,
                            prefillOptions: sharedOptions);
                    }
                    catch (Exception ex)
                    {
                        _mainWindow.ViewModel.ShowBanner($"Failed to open batch dialog: {ex.Message}");
                    }
                });

                return Task.FromResult(IpcEnvelope.Create(
                    IpcMessageType.Ack,
                    new IpcAckPayload(true, $"Opened Batch Download for {validUrls.Length} link(s)")));
            }

            case IpcMessageType.MediaStreamDetected:
            {
                MediaStreamDetectedPayload? payload = envelope.DeserializePayload<MediaStreamDetectedPayload>();
                if (payload is null || string.IsNullOrWhiteSpace(payload.StreamUrl))
                {
                    return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Error, new IpcAckPayload(false, "Missing stream URL")));
                }

                _clipboardMonitor?.SuppressNextUrl(payload.StreamUrl);
                DownloadRequestOptions streamOpts = BuildOptionsFromMediaPayload(payload);
                bool isSegmentedManifest = IsSegmentedStream(payload.StreamUrl, payload.MimeType);

                BringMainWindowToFront();
                _mainWindow?.DispatcherQueue.TryEnqueue(async () =>
                {
                    try
                    {
                        if (isSegmentedManifest)
                        {
                            await _mainWindow.OpenStreamDownloadDialogAsync(
                                payload.StreamUrl,
                                pageTitle: payload.Title,
                                prefillOptions: streamOpts);
                        }
                        else
                        {
                            string? suggestedName = BuildDirectMediaFileName(payload.Title, payload.StreamUrl);
                            await _mainWindow.OpenAddDownloadDialogAsync(
                                payload.StreamUrl,
                                streamOpts with { PreferredFileName = suggestedName });
                        }
                    }
                    catch (Exception ex)
                    {
                        _mainWindow.ViewModel.ShowBanner($"Failed to open media capture dialog: {ex.Message}");
                    }
                });

                return Task.FromResult(IpcEnvelope.Create(
                    IpcMessageType.Ack,
                    new IpcAckPayload(true, isSegmentedManifest ? "Opened Stream Download dialog" : "Opened Add Download dialog")));
            }

            default:
                return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Ack, new IpcAckPayload(true, "Received")));
        }
    }

    private void BringMainWindowToFront()
    {
        _mainWindow?.DispatcherQueue.TryEnqueue(() =>
        {
            if (_mainWindow is null) return;
            _mainWindow.AppWindow.Show();
            nint hwnd = WindowNative.GetWindowHandle(_mainWindow);
            ShowWindow(hwnd, SwRestore);
            SetForegroundWindow(hwnd);
            _mainWindow.Activate();
        });
    }

    private static bool IsSegmentedStream(string streamUrl, string? mimeType)
    {
        if (ViewModels.AddDownloadViewModel.IsStreamingManifestUrl(streamUrl))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(mimeType))
        {
            return mimeType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
                   mimeType.Contains("dash+xml", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string? BuildDirectMediaFileName(string? title, string streamUrl)
    {
        string urlExt = string.Empty;
        if (Uri.TryCreate(streamUrl, UriKind.Absolute, out Uri? uri))
        {
            urlExt = Path.GetExtension(uri.AbsolutePath);
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        string clean = FileNameResolver.SanitizeFileName(title.Trim());
        if (string.IsNullOrWhiteSpace(Path.GetExtension(clean)) && !string.IsNullOrWhiteSpace(urlExt))
        {
            clean = FileNameResolver.SanitizeFileName(clean + urlExt);
        }

        return clean;
    }

    private static DownloadRequestOptions BuildOptionsFromMediaPayload(MediaStreamDetectedPayload payload)
    {
        string? referer = null;
        string? userAgent = null;
        Dictionary<string, string>? cookies = null;
        Dictionary<string, string>? customHeaders = null;

        if (payload.Headers is { Count: > 0 })
        {
            customHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach ((string key, string value) in payload.Headers)
            {
                if (string.Equals(key, "Referer", StringComparison.OrdinalIgnoreCase))
                {
                    referer = value;
                }
                else if (string.Equals(key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    userAgent = value;
                }
                else if (string.Equals(key, "Cookie", StringComparison.OrdinalIgnoreCase))
                {
                    cookies = ParseCookieHeaderString(value);
                }
                else if (!string.IsNullOrWhiteSpace(key))
                {
                    customHeaders[key] = value;
                }
            }
        }

        referer ??= payload.PageUrl;

        return new DownloadRequestOptions
        {
            Referer = referer,
            UserAgent = userAgent,
            Cookies = cookies,
            CustomHeaders = customHeaders is { Count: > 0 } ? customHeaders : null
        };
    }

    private static Dictionary<string, string>? ParseCookieHeaderString(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pair in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0)
            {
                dict[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
            }
        }
        return dict.Count > 0 ? dict : null;
    }

    private void InitializeTrayAndDropTarget(ThemeService themeService, DownloadManager downloadManager)
    {
        if (_mainWindow is null) return;

        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Forrest.ico");
        _trayIcon = new TrayIconService(icoPath);
        _trayIcon.ShowMainWindowRequested += (_, _) => BringMainWindowToFront();
        _trayIcon.ToggleDropTargetRequested += (_, _) => _mainWindow.DispatcherQueue.TryEnqueue(ToggleDropTargetWindow);
        _trayIcon.PauseAllRequested += (_, _) => _mainWindow.DispatcherQueue.TryEnqueue(() =>
            _mainWindow.ViewModel.StopAllCommand.Execute(null));
        _trayIcon.ExitRequested += (_, _) => _mainWindow.DispatcherQueue.TryEnqueue(() => _mainWindow.RequestRealExit());

        _mainWindow.ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ViewModels.MainViewModel.ActiveCount) or nameof(ViewModels.MainViewModel.GlobalSpeedText))
            {
                int active = _mainWindow.ViewModel.ActiveCount;
                string speed = _mainWindow.ViewModel.GlobalSpeedText;
                _trayIcon?.UpdateToolTip(active > 0
                    ? $"ForrestDM • {active} active • {speed}"
                    : "Forrest Download Manager");
                _dropTargetWindow?.UpdateLiveStatus(active, speed);
            }
        };
    }

    private async Task InitializeClipboardAndStartupOverlaysAsync()
    {
        if (_mainWindow is null || _services is null) return;

        ICategoryRepository catRepo = _services.GetRequiredService<ICategoryRepository>();
        _clipboardMonitor = new ClipboardMonitorService(catRepo, _mainWindow.DispatcherQueue);
        _clipboardMonitor.DownloadUrlDetected += (_, url) =>
        {
            BringMainWindowToFront();
            _mainWindow.DispatcherQueue.TryEnqueue(async () =>
                await _mainWindow.OpenAddDownloadDialogAsync(initialUrl: url));
        };

        await SyncClipboardMonitorAsync();

        ISettingsRepository settings = _services.GetRequiredService<ISettingsRepository>();
        if (await settings.GetBoolAsync(SettingKeys.ShowDropTargetOnStartup, false))
        {
            ToggleDropTargetWindow();
        }
    }

    private async Task SyncClipboardMonitorAsync()
    {
        if (_clipboardMonitor is null || _services is null) return;
        ISettingsRepository settings = _services.GetRequiredService<ISettingsRepository>();
        _clipboardMonitor.IsEnabled = await settings.GetBoolAsync(SettingKeys.AutoMonitorClipboard, false);
    }

    private void ToggleDropTargetWindow()
    {
        if (_mainWindow is null || _services is null) return;

        if (_dropTargetWindow is null)
        {
            ThemeService themeService = _services.GetRequiredService<ThemeService>();
            _dropTargetWindow = new DropTargetWindow(themeService);
            _dropTargetWindow.OpenMainWindowRequested += (_, _) => BringMainWindowToFront();
            _dropTargetWindow.HideRequested += (_, _) =>
            {
                _dropTargetWindow?.AppWindow.Hide();
                _isDropTargetVisible = false;
            };
            _dropTargetWindow.UrlDropped += (_, url) =>
            {
                _clipboardMonitor?.SuppressNextUrl(url);
                BringMainWindowToFront();
                _mainWindow.DispatcherQueue.TryEnqueue(async () =>
                    await _mainWindow.OpenAddDownloadDialogAsync(initialUrl: url));
            };
            _dropTargetWindow.MultipleUrlsDropped += (_, urls) =>
            {
                BringMainWindowToFront();
                _mainWindow.DispatcherQueue.TryEnqueue(async () =>
                    await _mainWindow.OpenBatchDownloadDialogAsync(
                        string.Join(Environment.NewLine, urls),
                        preferClipboardTab: true));
            };
            _dropTargetWindow.Closed += (_, _) =>
            {
                _dropTargetWindow = null;
                _isDropTargetVisible = false;
            };
        }

        if (_isDropTargetVisible)
        {
            _dropTargetWindow.AppWindow.Hide();
            _isDropTargetVisible = false;
        }
        else
        {
            _dropTargetWindow.UpdateLiveStatus(
                _mainWindow.ViewModel.ActiveCount,
                _mainWindow.ViewModel.GlobalSpeedText);
            _dropTargetWindow.AppWindow.Show();
            _isDropTargetVisible = true;
        }
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        try
        {
            _dropTargetWindow?.Close();
            _dropTargetWindow = null;

            _trayIcon?.Dispose();
            _trayIcon = null;

            _clipboardMonitor?.Dispose();
            _clipboardMonitor = null;

            Task.Run(async () =>
            {
                if (_ipcServer is not null)
                {
                    await _ipcServer.DisposeAsync().ConfigureAwait(false);
                }

                if (_services is not null)
                {
                    await _services.DisposeAsync().ConfigureAwait(false);
                }
            }).Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Best-effort graceful shutdown
        }
        finally
        {
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            catch
            {
                // Ignore if already released or different thread context
            }

            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            Exit();
            Environment.Exit(0);
        }
    }

    private static async Task ForwardLaunchToExistingInstanceAsync(string pipeName, string[] args)
    {
        try
        {
            var client = new NamedPipeIpcClient(pipeName);
            string? url = ExtractLaunchUrl(args);
            IpcEnvelope msg = !string.IsNullOrWhiteSpace(url)
                ? IpcEnvelope.Create(IpcMessageType.AddDownload, new AddDownloadPayload { Url = url })
                : IpcEnvelope.Create(IpcMessageType.ShowMainWindow);

            await client.SendAsync(msg, TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Existing instance might be shutting down; exit cleanly
        }
    }

    private static string? ExtractLaunchUrl(string[] args)
    {
        for (int i = 1; i < args.Length; i++)
        {
            if (Uri.TryCreate(args[i], UriKind.Absolute, out Uri? uri) &&
                uri.Scheme is "http" or "https" or "ftp")
            {
                return args[i];
            }
        }

        return null;
    }

    private static string SanitizeUserKey() =>
        new string(Environment.UserName.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    private static string GetDefaultPipeName() => $"ForrestDM.Ipc.{SanitizeUserKey()}";

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);
}
