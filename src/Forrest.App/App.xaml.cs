using System.Runtime.InteropServices;
using Forrest.App.Services;
using Forrest.Core.Engine;
using Forrest.Core.Ipc;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Scheduling;
using Forrest.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace Forrest.App;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private ServiceProvider? _services;
    private NamedPipeIpcServer? _ipcServer;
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
        _mainWindow.Activate();
        await _mainWindow.InitializeViewModelAsync();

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
        services.AddSingleton(sp => new UrlProber(sp.GetRequiredService<ISiteLoginRepository>()));
        services.AddSingleton(sp => new DownloadManager(
            sp.GetRequiredService<ForrestDatabase>(),
            sp.GetRequiredService<IDownloadRepository>(),
            sp.GetRequiredService<ICategoryRepository>(),
            sp.GetRequiredService<IQueueRepository>(),
            sp.GetRequiredService<ISettingsRepository>(),
            ownsDatabase: false,
            siteLogins: sp.GetRequiredService<ISiteLoginRepository>()));
        services.AddSingleton(sp => new QueueSchedulerService(
            sp.GetRequiredService<IQueueRepository>(),
            sp.GetRequiredService<IDownloadRepository>(),
            sp.GetRequiredService<DownloadManager>()));
        services.AddSingleton<ThemeService>();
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
                AddDownloadPayload? payload = envelope.DeserializePayload<AddDownloadPayload>();
                if (payload is null || string.IsNullOrWhiteSpace(payload.Url))
                {
                    return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Error, new IpcAckPayload(false, "Missing URL")));
                }

                BringMainWindowToFront();
                _mainWindow?.DispatcherQueue.TryEnqueue(async () =>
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
                });

                return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Ack, new IpcAckPayload(true, "Opened Add Download dialog")));

            default:
                return Task.FromResult(IpcEnvelope.Create(IpcMessageType.Ack, new IpcAckPayload(true, "Received")));
        }
    }

    private void BringMainWindowToFront()
    {
        _mainWindow?.DispatcherQueue.TryEnqueue(() =>
        {
            if (_mainWindow is null) return;
            nint hwnd = WindowNative.GetWindowHandle(_mainWindow);
            ShowWindow(hwnd, SwRestore);
            SetForegroundWindow(hwnd);
            _mainWindow.Activate();
        });
    }

    private async void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        try
        {
            if (_ipcServer is not null)
            {
                await _ipcServer.DisposeAsync();
            }

            if (_services is not null)
            {
                await _services.DisposeAsync();
            }
        }
        catch
        {
            // Best-effort graceful shutdown
        }
        finally
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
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
