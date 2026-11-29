using Forrest.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Forrest.App.Controls;

public sealed partial class DownloadInspectorPanel : UserControl
{
    private DownloadItemViewModel? _current;

    public DownloadInspectorPanel()
    {
        InitializeComponent();
    }

    public event EventHandler? CloseRequested;
    public event EventHandler? OpenFolderRequested;
    public event EventHandler<long>? SpeedLimitRequested;

    public void BindDownload(DownloadItemViewModel? item)
    {
        _current = item;
        if (item is null)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            ContentScroll.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Visible;

        FileNameText.Text = item.FileName;
        StatusText.Text = item.StatusLabel;
        StatusText.Foreground = item.StatusBrush;
        CategoryText.Text = item.CategoryName;
        ShaStatusText.Text = $"SHA-256: {item.Sha256StatusText}";
        SavePathText.Text = item.SaveDirectory;
        ToolTipService.SetToolTip(SavePathText, item.FullFilePath);

        SizeText.Text = item.SizeSummaryText;
        ConnectionsText.Text = item.ConnectionsText;
        ResumeText.Text = item.ResumeLabel;
        UrlText.Text = item.FinalUrl;
        ToolTipService.SetToolTip(UrlText, item.FinalUrl);

        SpeedCapBox.Text = item.SpeedLimitBytesPerSec is > 0
            ? (item.SpeedLimitBytesPerSec.Value / 1024L).ToString()
            : "0";

        if (item.HasError)
        {
            ErrorBanner.Visibility = Visibility.Visible;
            ErrorText.Text = item.ErrorMessage ?? string.Empty;
        }
        else
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
        }

        SpeedGraph.UpdateSamples(item.SpeedHistory);
        SegmentVisualizer.UpdateSegments(item.Segments, item.TotalBytes);
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnOpenFolderClicked(object sender, RoutedEventArgs e) => OpenFolderRequested?.Invoke(this, EventArgs.Empty);

    private void OnApplySpeedCapClicked(object sender, RoutedEventArgs e)
    {
        long bytesPerSec = long.TryParse(SpeedCapBox.Text?.Trim(), out long kbps) && kbps > 0
            ? kbps * 1024L
            : 0L;
        SpeedLimitRequested?.Invoke(this, bytesPerSec);
    }

    private void OnCopyUrlClicked(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var pkg = new DataPackage();
        pkg.SetText(_current.Url);
        Clipboard.SetContent(pkg);
    }
}
