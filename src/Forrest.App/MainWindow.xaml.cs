using Forrest.App.Dialogs;
using Forrest.App.Services;
using Forrest.App.ViewModels;
using Forrest.Core.Engine;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Scheduling;
using Forrest.Core.Services;
using Forrest.Core.Theming;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using WinRT.Interop;

namespace Forrest.App;

public sealed partial class MainWindow : Window
{
    private readonly IServiceProvider _services;
    private readonly DownloadManager _downloadManager;
    private readonly ISettingsRepository _settings;
    private readonly UrlProber _prober;
    private readonly ThemeService _themeService;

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
        _settings = settings;
        _prober = prober;
        _themeService = themeService;

        ViewModel = new MainViewModel(
            downloadManager,
            scheduler,
            categories,
            queues,
            settings,
            themeService,
            DispatcherQueue);

        InitializeComponent();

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

        Closed += (_, _) => ViewModel.Dispose();
    }

    public MainViewModel ViewModel { get; }

    public event EventHandler? ToggleDropTargetRequested;

    private void OnToggleDropTargetClicked(object sender, RoutedEventArgs e) =>
        ToggleDropTargetRequested?.Invoke(this, EventArgs.Empty);

    public async Task InitializeViewModelAsync()
    {
        await ViewModel.LoadAsync();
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

        int defaultMaxConn = await _settings.GetIntAsync(SettingKeys.DefaultMaxConnections, 8);
        var addVm = new AddDownloadViewModel(
            _prober,
            ViewModel.Categories,
            ViewModel.Queues,
            defaultMaxConn,
            prefill,
            initialUrl);

        nint hwnd = WindowNative.GetWindowHandle(this);
        var dialog = new AddDownloadDialog(addVm, hwnd)
        {
            XamlRoot = RootShell.XamlRoot,
            RequestedTheme = _themeService.CurrentPalette.IsDarkMode ? ElementTheme.Dark : ElementTheme.Light
        };

        ContentDialogResult result = await dialog.ShowAsync();
        if (result is ContentDialogResult.Primary or ContentDialogResult.Secondary && addVm.CanEnqueue)
        {
            bool startNow = result == ContentDialogResult.Primary;
            try
            {
                await ViewModel.EnqueueFromDialogAsync(addVm.Url.Trim(), addVm.BuildOptions(), startNow);
            }
            catch (Exception ex)
            {
                ViewModel.ShowBanner($"Failed to add download: {ex.Message}");
            }
        }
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

    private void OnPhase2BToolClicked(object sender, RoutedEventArgs e)
    {
        string tool = (sender as FrameworkElement)?.Tag?.ToString() ?? "Tool";
        ViewModel.ShowBanner($"{tool} interface is scheduled for Phase 2B. Core backend engine support is already active in Forrest.Core.");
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
            await _downloadManager.ResumeDownloadAsync(vm.Id);
        }
    }

    private async void OnContextPauseClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItemViewModel vm })
        {
            await _downloadManager.PauseDownloadAsync(vm.Id);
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
