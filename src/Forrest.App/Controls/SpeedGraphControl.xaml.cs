using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace Forrest.App.Controls;

/// <summary>
/// Live vector sparkline displaying the last 60 seconds of download throughput.
/// </summary>
public sealed partial class SpeedGraphControl : UserControl
{
    public static readonly DependencyProperty SamplesProperty =
        DependencyProperty.Register(
            nameof(Samples),
            typeof(IReadOnlyList<double>),
            typeof(SpeedGraphControl),
            new PropertyMetadata(Array.Empty<double>(), OnSamplesChanged));

    private readonly Polygon _areaFill = new();
    private readonly Polyline _line = new() { StrokeThickness = 2.0, StrokeLineJoin = PenLineJoin.Round };

    public SpeedGraphControl()
    {
        InitializeComponent();
        GraphCanvas.Children.Add(_areaFill);
        GraphCanvas.Children.Add(_line);
        Loaded += (_, _) => Redraw();
    }

    public IReadOnlyList<double> Samples
    {
        get => (IReadOnlyList<double>)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public void UpdateSamples(IReadOnlyList<double> samples)
    {
        Samples = samples;
        Redraw();
    }

    private static void OnSamplesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SpeedGraphControl ctrl)
        {
            ctrl.Redraw();
        }
    }

    private void OnGraphSizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        double w = GraphCanvas.ActualWidth;
        double h = GraphCanvas.ActualHeight;
        IReadOnlyList<double> samples = Samples ?? Array.Empty<double>();

        double current = samples.Count > 0 ? samples[^1] : 0;
        double peak = samples.Count > 0 ? samples.Max() : 0;

        CurrentSpeedText.Text = FormatSpeed(current);
        PeakSpeedText.Text = $"Peak: {FormatSpeed(peak)}";

        if (w <= 2 || h <= 2)
        {
            return;
        }

        Color accentColor = (Application.Current?.Resources["GlassAccentBrush"] as SolidColorBrush)?.Color
            ?? Color.FromArgb(255, 56, 224, 178);

        _line.Stroke = new SolidColorBrush(accentColor);
        var fillBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        fillBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(95, accentColor.R, accentColor.G, accentColor.B) });
        fillBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(0, accentColor.R, accentColor.G, accentColor.B) });
        _areaFill.Fill = fillBrush;

        if (samples.Count < 2)
        {
            _line.Points = [new Point(0, h - 2), new Point(w, h - 2)];
            _areaFill.Points = [];
            return;
        }

        double maxVal = Math.Max(1024.0, peak * 1.15);
        int count = samples.Count;
        var linePts = new PointCollection();
        var fillPts = new PointCollection { new Point(0, h) };

        for (int i = 0; i < count; i++)
        {
            double x = i / (double)(count - 1) * w;
            double norm = Math.Clamp(samples[i] / maxVal, 0.0, 1.0);
            double y = (h - 4) - norm * (h - 10);

            linePts.Add(new Point(x, y));
            fillPts.Add(new Point(x, y));
        }

        fillPts.Add(new Point(w, h));
        _line.Points = linePts;
        _areaFill.Points = fillPts;
    }

    internal static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{bytesPerSec:F0} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024.0:F1} KB/s";
        return $"{bytesPerSec / (1024.0 * 1024.0):F2} MB/s";
    }
}
