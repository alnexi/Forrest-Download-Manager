using Forrest.App.Dialogs;
using Forrest.App.Services;
using Forrest.App.ViewModels;
using Forrest.App.Views;
using Forrest.Core.Engine;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Scheduling;
using Forrest.Core.Security;
using Forrest.Core.Services;
using Forrest.Core.Streaming;
using Forrest.Core.Theming;
using Forrest.Core.Transfer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace Forrest.App;

public sealed partial class MainWindow : Window
{
    private readonly IServiceProvider _services;
    private readonly DownloadManager _downloadManager;
    private readonly StreamDownloadService _streamService;
    private readonly ISettingsRepository _settings;
    private readonly ISecretProtector _secretProtector;
    private readonly UrlProber _prober;
    private readonly ThemeService _themeService;
    private readonly SchedulerView _schedulerView;
    private readonly SiteGrabberView _siteGrabberView;
    private readonly SettingsView _settingsView;
    private bool _allowRealExit;
    private bool _minimizeToTrayOnClose;

    public MainWindow(
        IServiceProvider services,
        DownloadManager downloadManager,
        QueueSchedulerService scheduler,
        ICategoryRepository categories,
        IQueueRepository queues,
        ISettingsRepository settings,
        UrlProber prober,
        ThemeService themeService)
    {
        _services = services;
        _downloadManager = downloadManager;
        _streamService = services.GetRequiredService<StreamDownloadService>();
        _settings = settings;
        _secretProtector = services.GetRequiredService<ISecretProtector>();
        _prober = prober;
        _themeService = themeService;

        ViewModel = new MainViewModel(
            downloadManager,
            services.GetRequiredService<IDownloadRepository>(),
            _streamService,
            scheduler,
            categories,
            queues,
            settings,
            themeService,
            DispatcherQueue);

        _schedulerView = new SchedulerView(services.GetRequiredService<SchedulerViewModel>());
        _siteGrabberView = new SiteGrabberView(services.GetRequiredService<SiteGrabberViewModel>());
        _settingsView = new SettingsView(services.GetRequiredService<SettingsViewModel>());

        InitializeComponent();

        SchedulerHost.Content = _schedulerView;
        SiteGrabberHost.Content = _siteGrabberView;
        SettingsHost.Content = _settingsView;

        nint hwnd = WindowNative.GetWindowHandle(this);
        _settingsView.SetOwnerWindowHandle(hwnd);

        _siteGrabberView.ViewModel.StatusNotification += (_, msg) =>
            DispatcherQueue.TryEnqueue(() => ViewModel.ShowBanner(msg));
        _settingsView.ViewModel.SettingsApplied += async (_, _) =>
        {
            _minimizeToTrayOnClose = _settingsView.ViewModel.MinimizeToTrayOnClose;
            await ViewModel.RefreshCategoriesAndQueuesAsync();
            SettingsApplied?.Invoke(this, EventArgs.Empty);
        };

        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Forrest.ico");
        if (File.Exists(icoPath))
        {
            AppWindow.SetIcon(icoPath);
        }

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragTitleBar);

        try
        {
            if (DesktopAcrylicController.IsSupported())
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
            }
        }
        catch
        {
            // Fallback gracefully to solid GlassBackdropBrush on older Windows builds
        }

        AppWindow.Resize(new Windows.Graphics.SizeInt32(1320, 820));

        _themeService.AttachWindow(this);
        _themeService.ThemeChanged += (_, p) => DispatcherQueue.TryEnqueue(() => UpdateAmbientAuras(p));
        UpdateAmbientAuras(_themeService.CurrentPalette);

        ThemeStudio.BindThemeService(_themeService);

        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.SelectedDownload))
            {
                InspectorPanel.BindDownload(ViewModel.SelectedDownload);
            }
            else if (e.PropertyName == nameof(MainViewModel.ActiveSection))
            {
                ThemeStudio.SetActive(ViewModel.IsThemeStudioSection);
                if (ViewModel.IsSchedulerSection)
                {
                    _ = _schedulerView.ViewModel.LoadAsync();
                }
                else if (ViewModel.IsSettingsSection)
                {
                    _ = _settingsView.ViewModel.LoadAsync();
                }
            }
        };

        ViewModel.ProgressTickForInspector += (_, vm) => InspectorPanel.BindDownload(vm);

        InspectorPanel.CloseRequested += (_, _) => ViewModel.IsInspectorOpen = false;
        InspectorPanel.OpenFolderRequested += (_, _) => ViewModel.OpenSelectedFolderCommand.Execute(null);
        InspectorPanel.SpeedLimitRequested += async (_, bytesPerSec) => await ViewModel.ApplySelectedDownloadSpeedLimitAsync(bytesPerSec);

        Activated += (_, e) =>
        {
            bool active = e.WindowActivationState != WindowActivationState.Deactivated;
            ThemeStudio.SetActive(active && ViewModel.IsThemeStudioSection);
        };

        AppWindow.Closing += OnAppWindowClosing;
        Closed += (_, _) =>
        {
            _siteGrabberView.ViewModel.Dispose();
            ViewModel.Dispose();
        };
    }

    public MainViewModel ViewModel { get; }

    public event EventHandler? ToggleDropTargetRequested;
    public event EventHandler? SettingsApplied;

    public void RequestRealExit()
    {
        _allowRealExit = true;
        Close();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_minimizeToTrayOnClose && !_allowRealExit)
        {
            args.Cancel = true;
            sender.Hide();
        }
    }

    private void OnToggleDropTargetClicked(object sender, RoutedEventArgs e) =>
        ToggleDropTargetRequested?.Invoke(this, EventArgs.Empty);

    public async Task InitializeViewModelAsync()
    {
        await ViewModel.LoadAsync();
        await _schedulerView.ViewModel.LoadAsync();
        await _settingsView.ViewModel.LoadAsync();
        _minimizeToTrayOnClose = _settingsView.ViewModel.MinimizeToTrayOnClose;
        InspectorPanel.BindDownload(ViewModel.SelectedDownload);
    }

    public async Task OpenAddDownloadDialogAsync(string? initialUrl = null, DownloadRequestOptions? prefill = null)
    {
        if (string.IsNullOrWhiteSpace(initialUrl))
        {
            try
            {
                DataPackageView view = Clipboard.GetContent();
                if (view.Contains(StandardDataFormats.Text))
                {
                    string clip = await view.GetTextAsync();
                    initialUrl = AddDownloadViewModel.TryExtractClipboardUrl(clip);
                }
            }
            catch
            {
                // Ignore clipboard access failure
            }
        }

        if (!string.IsNullOrWhiteSpace(initialUrl) && AddDownloadViewModel.IsStreamingManifestUrl(initialUrl))
        {
            await OpenStreamDownloadDialogAsync(
                initialUrl.Trim(),
                pageTitle: prefill?.PreferredFileName,
                prefillOptions: prefill,
                explicitFileName: prefill?.PreferredFileName);
            return;
        }

        int defaultMaxConn = await _settings.GetIntAsync(SettingKeys.DefaultMaxConnections, 8);
        DownloadRequestOptions mergedPrefill = await MergeGlobalDefaultsAsync(prefill);
        var addVm = new AddDownloadViewModel(
            _prober,
            ViewModel.Categories,
            ViewModel.Queues,
            defaultMaxConn,
            mergedPrefill,
            initialUrl);

        nint hwnd = WindowNative.GetWindowHandle(this);
        var dialog = new AddDownloadDialog(addVm, hwnd)
        {
            XamlRoot = RootShell.XamlRoot,
            RequestedTheme = _themeService.CurrentPalette.IsDarkMode ? ElementTheme.Dark : ElementTheme.Light
        };

        ContentDialogResult result = await dialog.ShowAsync();
        if (dialog.SwitchToStreamRequested ||
            (result == ContentDialogResult.Primary && AddDownloadViewModel.IsStreamingManifestUrl(addVm.Url)))
        {
            await OpenStreamDownloadDialogAsync(
                addVm.Url.Trim(),
                pageTitle: addVm.FileName,
                prefillOptions: addVm.BuildOptions(),
                explicitFileName: addVm.FileName);
            return;
        }

        if (result is ContentDialogResult.Primary or ContentDialogResult.Secondary && addVm.CanEnqueue)
        {
            bool startNow = result == ContentDialogResult.Primary;
            try
            {
                DownloadRequestOptions finalOptions = await MergeGlobalDefaultsAsync(addVm.BuildOptions());
                await ViewModel.EnqueueFromDialogAsync(addVm.Url.Trim(), finalOptions, startNow);
            }
            catch (Exception ex)
            {
                ViewModel.ShowBanner($"Failed to add download: {ex.Message}");
            }
        }
    }

    public async Task OpenStreamDownloadDialogAsync(
        string streamUrl,
        string? pageTitle = null,
        DownloadRequestOptions? prefillOptions = null,
        string? explicitFileName = null)
    {
        int defaultMaxConn = await _settings.GetIntAsync(SettingKeys.DefaultMaxConnections, 8);
        DownloadRequestOptions mergedOptions = await MergeGlobalDefaultsAsync(prefillOptions);

        var streamVm = new StreamDownloadViewModel(
            _streamService,
            ViewModel.Categories,
            streamUrl,
            pageTitle,
            mergedOptions,
            defaultMaxConn,
            explicitFileName);

        nint hwnd = WindowNative.GetWindowHandle(this);
        var dialog = new StreamDownloadDialog(streamVm, hwnd)
        {
            XamlRoot = RootShell.XamlRoot,
            RequestedTheme = _themeService.CurrentPalette.IsDarkMode ? ElementTheme.Dark : ElementTheme.Light
        };

        ContentDialogResult result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && streamVm.CanDownload)
        {
            try
            {
                StreamDownloadRequest request = streamVm.BuildRequest();
                await ViewModel.StartStreamDownloadAsync(request, streamVm.DetectedFormat, streamVm.VideoCategoryId);
            }
            catch (Exception ex)
            {
                ViewModel.ShowBanner($"Failed to start stream download: {ex.Message}");
            }
        }
    }

    public async Task OpenBatchDownloadDialogAsync(
        string? initialText = null,
        bool preferClipboardTab = false,
        DownloadRequestOptions? prefillOptions = null)
    {
        if (string.IsNullOrWhiteSpace(initialText))
        {
            try
            {
                DataPackageView view = Clipboard.GetContent();
                if (view.Contains(StandardDataFormats.Text))
                {
                    initialText = await view.GetTextAsync();
                }
            }
            catch
            {
                // Ignore clipboard lock
            }
        }

        var batchVm = new BatchDownloadViewModel(ViewModel.Categories, ViewModel.Queues, initialText, preferClipboardTab);
        nint hwnd = WindowNative.GetWindowHandle(this);
        var dialog = new BatchDownloadDialog(batchVm, hwnd)
        {
            XamlRoot = RootShell.XamlRoot,
            RequestedTheme = _themeService.CurrentPalette.IsDarkMode ? ElementTheme.Dark : ElementTheme.Light
        };

        ContentDialogResult result = await dialog.ShowAsync();
        if (result is ContentDialogResult.Primary or ContentDialogResult.Secondary && batchVm.CanEnqueue)
        {
            bool startAll = result == ContentDialogResult.Primary;
            IReadOnlyList<string> urls = batchVm.GetUrlsToEnqueue();
            DownloadRequestOptions seeded = prefillOptions is not null
                ? prefillOptions with
                {
                    CategoryId = batchVm.SelectedCategory?.Id,
                    QueueId = batchVm.SelectedQueue?.Id,
                    SaveDirectory = string.IsNullOrWhiteSpace(batchVm.SaveDirectory) ? prefillOptions.SaveDirectory : batchVm.SaveDirectory.Trim()
                }
                : new DownloadRequestOptions
                {
                    CategoryId = batchVm.SelectedCategory?.Id,
                    QueueId = batchVm.SelectedQueue?.Id,
                    SaveDirectory = string.IsNullOrWhiteSpace(batchVm.SaveDirectory) ? null : batchVm.SaveDirectory.Trim()
                };
            DownloadRequestOptions baseOpts = await MergeGlobalDefaultsAsync(seeded);

            int added = 0;
            foreach (string url in urls)
            {
                try
                {
                    await ViewModel.EnqueueFromDialogAsync(url, baseOpts, startAll);
                    added++;
                }
                catch
                {
                    // Continue remaining batch URLs
                }
            }

            ViewModel.ShowBanner($"Batch enqueue complete: {added}/{urls.Count} download(s) added.");
        }
    }

    private async Task<DownloadRequestOptions> MergeGlobalDefaultsAsync(DownloadRequestOptions? baseOpts)
    {
        DownloadRequestOptions opts = baseOpts ?? new DownloadRequestOptions();

        if (opts.Proxy is null)
        {
            string? ptRaw = await _settings.GetAsync(SettingKeys.ProxyTypeSetting);
            if (Enum.TryParse<ProxyType>(ptRaw, out ProxyType pt) && pt != ProxyType.System)
            {
                string? host = await _settings.GetAsync(SettingKeys.ProxyHost);
                string? portText = await _settings.GetAsync(SettingKeys.ProxyPort);
                string? user = await _settings.GetAsync(SettingKeys.ProxyUsername);
                string? encPass = await _settings.GetAsync(SettingKeys.ProxyEncryptedPassword);
                string? pass = null;
                if (!string.IsNullOrWhiteSpace(encPass))
                {
                    try { pass = _secretProtector.Unprotect(encPass); } catch { }
                }

                int? port = int.TryParse(portText, out int p) ? p : null;
                opts = opts with
                {
                    Proxy = new ProxyConfiguration
                    {
                        Type = pt,
                        Host = host,
                        Port = port,
                        Username = user,
                        Password = pass
                    }
                };
            }
        }

        if (string.IsNullOrWhiteSpace(opts.UserAgent))
        {
            string? defaultUa = await _settings.GetAsync(SettingKeys.DefaultUserAgent);
            if (!string.IsNullOrWhiteSpace(defaultUa))
            {
                opts = opts with { UserAgent = defaultUa };
            }
        }

        return opts;
    }

    private void UpdateAmbientAuras(ForestThemePalette p)
    {
        var primaryBrush = new RadialGradientBrush
        {
            Center = new Point(0.18, 0.12),
            GradientOrigin = new Point(0.18, 0.12),
            RadiusX = 0.65,
            RadiusY = 0.65
        };
        primaryBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = ThemeService.ToUiColor(p.AmbientAuraPrimary) });
        primaryBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Windows.UI.Color.FromArgb(0, p.AmbientAuraPrimary.R, p.AmbientAuraPrimary.G, p.AmbientAuraPrimary.B) });
        AmbientPrimaryAura.Background = primaryBrush;

        var secondaryBrush = new RadialGradientBrush
        {
            Center = new Point(0.85, 0.85),
            GradientOrigin = new Point(0.85, 0.85),
            RadiusX = 0.60,
            RadiusY = 0.60
        };
        secondaryBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = ThemeService.ToUiColor(p.AmbientAuraSecondary) });
        secondaryBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Windows.UI.Color.FromArgb(0, p.AmbientAuraSecondary.R, p.AmbientAuraSecondary.G, p.AmbientAuraSecondary.B) });
        AmbientSecondaryAura.Background = secondaryBrush;
    }

    private async void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (ctrl && e.Key == VirtualKey.N)
        {
            e.Handled = true;
            await OpenAddDownloadDialogAsync();
            return;
        }

        if (ctrl && e.Key == VirtualKey.F)
        {
            e.Handled = true;
            SearchBox.Focus(FocusState.Programmatic);
            return;
        }

        bool typingInInput = FocusManager.GetFocusedElement(RootShell.XamlRoot) is TextBox or PasswordBox;
        if (!typingInInput && ctrl && e.Key == VirtualKey.V)
        {
            e.Handled = true;
            await OpenAddDownloadDialogAsync();
            return;
        }

        if (!typingInInput && e.Key == VirtualKey.Delete && ViewModel.SelectedDownload is { } sel)
        {
            e.Handled = true;
            await PromptDeleteAsync(sel, deleteFromDiskDefault: false);
        }
    }

    private void OnSidebarFilterClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SidebarFilterItem filter })
        {
            ViewModel.SelectedFilter = filter;
        }
    }

    private async void OnAddUrlClicked(object sender, RoutedEventArgs e) => await OpenAddDownloadDialogAsync();

    private async void OnDeleteSelectedClicked(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedDownload is { } sel)
        {
            await PromptDeleteAsync(sel, deleteFromDiskDefault: false);
        }
    }

    private async void OnOpenSchedulerClicked(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowSchedulerCommand.Execute(null);
        await _schedulerView.ViewModel.LoadAsync();
    }

    private async void OnOpenBatchDialogClicked(object sender, RoutedEventArgs e) =>
        await OpenBatchDownloadDialogAsync();

    private void OnOpenSiteGrabberClicked(object sender, RoutedEventArgs e) =>
        ViewModel.ShowSiteGrabberCommand.Execute(null);

    private async void OnImportListClicked(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add(".ef2");
        picker.FileTypeFilter.Add(".txt");
        picker.FileTypeFilter.Add(".json");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        StorageFile? file = await picker.PickSingleFileAsync();
        if (file is null) return;

        try
        {
            string content = await File.ReadAllTextAsync(file.Path);
            IReadOnlyList<TransferDownloadEntry> entries = Path.GetExtension(file.Path).ToLowerInvariant() switch
            {
                ".ef2" => DownloadListTransferService.ParseEf2(content),
                ".json" => DownloadListTransferService.ParseJson(content).Entries,
                _ => DownloadListTransferService.ParseText(content)
            };

            int count = await ViewModel.ImportTransferEntriesAsync(entries, startImmediately: false);
            ViewModel.ShowBanner($"Imported {count} of {entries.Count} download(s) from '{file.Name}'.");
        }
        catch (Exception ex)
        {
            ViewModel.ShowBanner($"Import failed: {ex.Message}");
        }
    }

    private async void OnExportAllEf2Clicked(object sender, RoutedEventArgs e) =>
        await ExportListAsync("forrest-downloads.ef2", ".ef2", selectedOnly: false);

    private async void OnExportAllTxtClicked(object sender, RoutedEventArgs e) =>
        await ExportListAsync("forrest-downloads.txt", ".txt", selectedOnly: false);

    private async void OnExportAllJsonClicked(object sender, RoutedEventArgs e) =>
        await ExportListAsync("forrest-downloads.json", ".json", selectedOnly: false);

    private async void OnExportSelectedEf2Clicked(object sender, RoutedEventArgs e) =>
        await ExportListAsync("forrest-selected.ef2", ".ef2", selectedOnly: true);

    private async Task ExportListAsync(string defaultName, string ext, bool selectedOnly)
    {
        ForrestExportPackage pkg = ViewModel.BuildExportPackage(selectedOnly);
        if (pkg.Entries.Count == 0)
        {
            ViewModel.ShowBanner("No downloads to export.");
            return;
        }

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = Path.GetFileNameWithoutExtension(defaultName)
        };
        picker.FileTypeChoices.Add($"{ext.TrimStart('.').ToUpperInvariant()} File", [ext]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        StorageFile? file = await picker.PickSaveFileAsync();
        if (file is null) return;

        string serialized = ext.ToLowerInvariant() switch
        {
            ".ef2" => DownloadListTransferService.SerializeEf2(pkg.Entries),
            ".json" => DownloadListTransferService.SerializeJson(pkg),
            _ => DownloadListTransferService.SerializeText(pkg.Entries)
        };

        await File.WriteAllTextAsync(file.Path, serialized);
        ViewModel.ShowBanner($"Exported {pkg.Entries.Count} download(s) to '{file.Name}'.");
    }

    private void OnTableSortClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string col } &&
            Enum.TryParse<DownloadSortField>(col, out DownloadSortField field))
        {
            ViewModel.SortBy(field);
        }
    }

    private async void OnSpeedPresetClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string raw } && long.TryParse(raw, out long bytesPerSec))
        {
            await ViewModel.ApplyGlobalSpeedLimitAsync(bytesPerSec);
        }
    }

    private async void OnCustomGlobalSpeedClicked(object sender, RoutedEventArgs e)
    {
        long bytesPerSec = long.TryParse(GlobalSpeedInput.Text?.Trim(), out long kbps) && kbps > 0
            ? kbps * 1024L
            : 0L;
        await ViewModel.ApplyGlobalSpeedLimitAsync(bytesPerSec);
    }

    private async void OnStartQueueMenuClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: long qId })
        {
            await ViewModel.StartQueueCommand.ExecuteAsync(qId);
        }
    }

    private async void OnStopQueueMenuClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: long qId })
        {
            await ViewModel.StopQueueCommand.ExecuteAsync(qId);
        }
    }

    private async void OnContextResumeClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItemViewModel vm })
        {
            await ViewModel.ResumeDownloadAsync(vm.Id);
        }
    }

    private async void OnContextPauseClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItemViewModel vm })
        {
            await ViewModel.PauseDownloadAsync(vm.Id);
        }
    }

    private async void OnContextRefreshAddressClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DownloadItemViewModel vm }) return;

        var refreshVm = new RefreshAddressViewModel(vm.Model);
        var dialog = new RefreshAddressDialog(refreshVm)
        {
            XamlRoot = RootShell.XamlRoot,
            RequestedTheme = _themeService.CurrentPalette.IsDarkMode ? ElementTheme.Dark : ElementTheme.Light
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && refreshVm.CanRefresh)
        {
            try
            {
                await _downloadManager.RefreshDownloadAddressAsync(
                    vm.Id,
                    refreshVm.NewUrl.Trim(),
                    refreshVm.BuildUpdatedOptions());
                await _downloadManager.ResumeDownloadAsync(vm.Id);
            }
            catch (Exception ex)
            {
                ViewModel.ShowBanner($"Failed to refresh address: {ex.Message}");
            }
        }
    }

    private void OnContextOpenFileClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItemViewModel vm })
        {
            ViewModel.SelectedDownload = vm;
            ViewModel.OpenSelectedFileCommand.Execute(null);
        }
    }

    private void OnContextOpenFolderClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItemViewModel vm })
        {
            ViewModel.SelectedDownload = vm;
            ViewModel.OpenSelectedFolderCommand.Execute(null);
        }
    }

    private void OnContextCopyUrlClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItemViewModel vm })
        {
            var pkg = new DataPackage();
            pkg.SetText(vm.Url);
            Clipboard.SetContent(pkg);
        }
    }

    private void OnContextInspectClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItemViewModel vm })
        {
            ViewModel.SelectedDownload = vm;
            ViewModel.IsInspectorOpen = true;
            InspectorPanel.BindDownload(vm);
        }
    }

    private async void OnContextRemoveListClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItemViewModel vm })
        {
            await ViewModel.DeleteDownloadAsync(vm, deleteFromDisk: false);
        }
    }

    private async void OnContextDeleteDiskClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItemViewModel vm })
        {
            await PromptDeleteAsync(vm, deleteFromDiskDefault: true);
        }
    }

    private async Task PromptDeleteAsync(DownloadItemViewModel vm, bool deleteFromDiskDefault)
    {
        var checkBox = new CheckBox
        {
            Content = "Also delete downloaded file from disk",
            IsChecked = deleteFromDiskDefault
        };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = $"Remove \"{vm.FileName}\" from Forrest?",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(checkBox);

        var confirm = new ContentDialog
        {
            Title = "Delete Download",
            Content = panel,
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootShell.XamlRoot,
            RequestedTheme = _themeService.CurrentPalette.IsDarkMode ? ElementTheme.Dark : ElementTheme.Light
        };

        if (await confirm.ShowAsync() == ContentDialogResult.Primary)
        {
            await ViewModel.DeleteDownloadAsync(vm, checkBox.IsChecked == true);
        }
    }
}
