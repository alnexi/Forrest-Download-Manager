using Forrest.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace Forrest.App.Controls;

public sealed record SegmentLaneView(
    string IndexLabel,
    double ProgressPercent,
    string BytesLabel,
    Brush StatusBrush);

/// <summary>
/// Renders IDM-style unified contiguous byte-map and individual segment progress lanes (#1..#32).
/// </summary>
public sealed partial class SegmentVisualizerControl : UserControl
{
    private IReadOnlyList<SegmentProgressSnapshot> _segments = Array.Empty<SegmentProgressSnapshot>();
    private long _totalBytes;

    public SegmentVisualizerControl()
    {
        InitializeComponent();
    }

    public void UpdateSegments(IReadOnlyList<SegmentProgressSnapshot> segments, long? totalBytes)
    {
        _segments = segments ?? Array.Empty<SegmentProgressSnapshot>();
        _totalBytes = totalBytes ?? _segments.Sum(s => s.EndByte >= s.StartByte ? s.EndByte - s.StartByte + 1 : 0);

        SegmentCountText.Text = _segments.Count == 1 ? "1 segment" : $"{_segments.Count} segments";
        RedrawUnifiedMap();
        UpdateLanes();
    }

    private void OnMapSizeChanged(object sender, SizeChangedEventArgs e) => RedrawUnifiedMap();

    private void RedrawUnifiedMap()
    {
        UnifiedMapCanvas.Children.Clear();
        double w = UnifiedMapCanvas.ActualWidth;
        double h = UnifiedMapCanvas.ActualHeight;
        if (w <= 2 || h <= 2 || _totalBytes <= 0 || _segments.Count == 0)
        {
            return;
        }

        foreach (SegmentProgressSnapshot seg in _segments)
        {
            if (seg.EndByte < seg.StartByte)
            {
                continue;
            }

            double left = (seg.StartByte / (double)_totalBytes) * w;
            long segLen = seg.EndByte - seg.StartByte + 1;
            double segWidth = (segLen / (double)_totalBytes) * w;
            double fillWidth = Math.Clamp((seg.DownloadedBytes / (double)segLen) * segWidth, 0, segWidth);

            if (fillWidth < 0.8 && seg.DownloadedBytes > 0)
            {
                fillWidth = 1.0;
            }

            if (fillWidth <= 0)
            {
                continue;
            }

            var rect = new Rectangle
            {
                Width = fillWidth,
                Height = h,
                Fill = GetStatusBrush(seg.Status)
            };
            Canvas.SetLeft(rect, left);
            Canvas.SetTop(rect, 0);
            UnifiedMapCanvas.Children.Add(rect);
        }
    }

    private void UpdateLanes()
    {
        var lanes = new List<SegmentLaneView>(_segments.Count);
        foreach (SegmentProgressSnapshot seg in _segments.OrderBy(s => s.SegmentIndex))
        {
            long totalLen = seg.EndByte >= seg.StartByte ? seg.EndByte - seg.StartByte + 1 : 0;
            double pct = totalLen > 0 ? Math.Clamp(seg.DownloadedBytes * 100.0 / totalLen, 0, 100) : 0;
            lanes.Add(new SegmentLaneView(
                $"#{seg.SegmentIndex + 1}",
                pct,
                $"{FormatBytes(seg.DownloadedBytes)} / {FormatBytes(totalLen)}",
                GetStatusBrush(seg.Status)));
        }

        SegmentLanesList.ItemsSource = lanes;
    }

    private static Brush GetStatusBrush(SegmentStatus status)
    {
        ResourceDictionary? res = Application.Current?.Resources;
        string key = status switch
        {
            SegmentStatus.Completed => "GlassSuccessBrush",
            SegmentStatus.Active => "GlassAccentBrush",
            SegmentStatus.Paused => "GlassWarningBrush",
            SegmentStatus.Failed => "GlassDangerBrush",
            _ => "GlassTextMutedBrush"
        };

        if (res is not null && res.TryGetValue(key, out object? val) && val is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Color.FromArgb(255, 56, 224, 178));
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}
