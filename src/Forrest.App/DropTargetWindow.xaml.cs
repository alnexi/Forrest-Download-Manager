using System.Runtime.InteropServices;
using Forrest.App.Services;
using Forrest.Core.Batch;
using Forrest.Core.Theming;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using WinRT.Interop;

namespace Forrest.App;

/// <summary>
/// Floating always-on-top Liquid Glass drop target basket for quick drag-and-drop URL capture.
/// </summary>
public sealed partial class DropTargetWindow : Window
{
    private readonly ThemeService _themeService;
    private bool _isDraggingWindow;
    private PointInt32 _dragStartCursor;
    private PointInt32 _dragStartWindowPos;

    public DropTargetWindow(ThemeService themeService)
    {
        _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        InitializeComponent();

        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Forrest.ico");
        if (File.Exists(icoPath))
        {
            AppWindow.SetIcon(icoPath);
        }

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(false, false);
        }

        try
        {
            if (DesktopAcrylicController.IsSupported())
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
            }
        }
        catch
        {
            // Fallback gracefully
        }

        AppWindow.Resize(new SizeInt32(108, 108));
        PositionNearBottomRight();

        _themeService.ThemeChanged += OnThemeChanged;
        ApplyTheme(_themeService.CurrentPalette);
    }

    public event EventHandler<string?>? UrlDropped;
    public event EventHandler<IReadOnlyList<string>>? MultipleUrlsDropped;
    public event EventHandler? OpenMainWindowRequested;
    public event EventHandler? HideRequested;

    public void UpdateLiveStatus(int activeCount, string globalSpeedText)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            StatusBadgeText.Text = activeCount > 0 ? globalSpeedText : "Drop URL";
        });
    }

    private void PositionNearBottomRight()
    {
        nint hwnd = WindowNative.GetWindowHandle(this);
        Microsoft.UI.WindowId windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        DisplayArea display = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
        RectInt32 work = display.WorkArea;
        AppWindow.Move(new PointInt32(work.X + work.Width - 136, work.Y + work.Height - 140));
    }

    private void OnThemeChanged(object? sender, ForestThemePalette palette)
    {
        DispatcherQueue.TryEnqueue(() => ApplyTheme(palette));
    }

    private void ApplyTheme(ForestThemePalette palette)
    {
        DropRoot.RequestedTheme = palette.IsDarkMode ? ElementTheme.Dark : ElementTheme.Light;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.Text) || e.DataView.Contains(StandardDataFormats.WebLink))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Download with Forrest";
            e.DragUIOverride.IsCaptionVisible = true;
            TileBorder.BorderBrush = Application.Current.Resources["GlassHairlineSelectedBrush"] as Brush;
        }
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        TileBorder.BorderBrush = Application.Current.Resources["GlassDropBorderBrush"] as Brush;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        TileBorder.BorderBrush = Application.Current.Resources["GlassDropBorderBrush"] as Brush;

        if (e.DataView.Contains(StandardDataFormats.WebLink))
        {
            Uri? uri = await e.DataView.GetWebLinkAsync();
            if (uri is not null)
            {
                UrlDropped?.Invoke(this, uri.AbsoluteUri);
            }
            return;
        }

        if (e.DataView.Contains(StandardDataFormats.Text))
        {
            string text = await e.DataView.GetTextAsync();
            IReadOnlyList<string> urls = UrlListExtractor.ExtractUrls(text);
            if (urls.Count > 1)
            {
                MultipleUrlsDropped?.Invoke(this, urls);
            }
            else if (urls.Count == 1)
            {
                UrlDropped?.Invoke(this, urls[0]);
            }
        }
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(DropRoot).Properties.IsLeftButtonPressed)
        {
            _isDraggingWindow = true;
            GetCursorPos(out _dragStartCursor);
            _dragStartWindowPos = AppWindow.Position;
            DropRoot.CapturePointer(e.Pointer);
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingWindow) return;

        GetCursorPos(out PointInt32 current);
        int dx = current.X - _dragStartCursor.X;
        int dy = current.Y - _dragStartCursor.Y;
        AppWindow.Move(new PointInt32(_dragStartWindowPos.X + dx, _dragStartWindowPos.Y + dy));
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isDraggingWindow)
        {
            _isDraggingWindow = false;
            DropRoot.ReleasePointerCapture(e.Pointer);
        }
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) =>
        OpenMainWindowRequested?.Invoke(this, EventArgs.Empty);

    private void OnAddUrlMenuClicked(object sender, RoutedEventArgs e) =>
        UrlDropped?.Invoke(this, null);

    private void OnOpenMainMenuClicked(object sender, RoutedEventArgs e) =>
        OpenMainWindowRequested?.Invoke(this, EventArgs.Empty);

    private void OnHideMenuClicked(object sender, RoutedEventArgs e) =>
        HideRequested?.Invoke(this, EventArgs.Empty);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointInt32 lpPoint);
}
