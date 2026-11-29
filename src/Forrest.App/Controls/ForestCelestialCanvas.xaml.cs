using System.Diagnostics;
using Forrest.App.Services;
using Forrest.Core.Theming;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace Forrest.App.Controls;

/// <summary>
/// Interactive procedural WinUI 3 Forest Celestial canvas with 60fps sunlit/moonlit beams,
/// multi-layer tree parallax, twinkling stars, and animated bird/bat wildlife.
/// </summary>
public sealed partial class ForestCelestialCanvas : UserControl
{
    public static readonly DependencyProperty CelestialPositionProperty =
        DependencyProperty.Register(
            nameof(CelestialPosition),
            typeof(double),
            typeof(ForestCelestialCanvas),
            new PropertyMetadata(ForestThemePaletteEngine.DefaultPosition, OnPositionChanged));

    public static readonly DependencyProperty InteractiveParallaxProperty =
        DependencyProperty.Register(
            nameof(InteractiveParallax),
            typeof(bool),
            typeof(ForestCelestialCanvas),
            new PropertyMetadata(true));

    private readonly Rectangle _skyRect = new();
    private readonly LinearGradientBrush _skyBrush = new() { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };

    private readonly Ellipse _orbGlow = new();
    private readonly Ellipse _orbBody = new();

    private readonly List<(Ellipse Star, double Nx, double Ny, double Phase)> _stars = [];
    private readonly List<Polygon> _beams = [];

    private readonly Polygon _farCanopy = new();
    private readonly Polygon _midCanopy = new();
    private readonly Polygon _nearCanopy = new();

    private readonly Path _birdPath = new();
    private readonly Path _batPath = new();

    private double _targetParallaxX;
    private double _targetParallaxY;
    private double _currentParallaxX;
    private double _currentParallaxY;
    private double _lastWidth;
    private double _lastHeight;
    private bool _isRenderingHooked;
    private bool _isWindowActive = true;
    private readonly long _startTick = Stopwatch.GetTimestamp();

    public ForestCelestialCanvas()
    {
        InitializeComponent();
        BuildScenePrimitives();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        PointerMoved += OnPointerMoved;
        PointerExited += OnPointerExited;
    }

    public double CelestialPosition
    {
        get => (double)GetValue(CelestialPositionProperty);
        set => SetValue(CelestialPositionProperty, value);
    }

    public bool InteractiveParallax
    {
        get => (bool)GetValue(InteractiveParallaxProperty);
        set => SetValue(InteractiveParallaxProperty, value);
    }

    public void SetWindowActive(bool active)
    {
        _isWindowActive = active;
        UpdateRenderingHook();
    }

    private static void OnPositionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ForestCelestialCanvas canvas)
        {
            canvas.ApplyPalette(ForestThemePaletteEngine.Evaluate((double)e.NewValue));
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyPalette(ForestThemePaletteEngine.Evaluate(CelestialPosition));
        RebuildGeometry();
        UpdateRenderingHook();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        UnhookRendering();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        SceneCanvas.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        _lastWidth = e.NewSize.Width;
        _lastHeight = e.NewSize.Height;
        RebuildGeometry();
        ApplyPalette(ForestThemePaletteEngine.Evaluate(CelestialPosition));
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!InteractiveParallax || _lastWidth <= 0 || _lastHeight <= 0)
        {
            return;
        }

        Point pt = e.GetCurrentPoint(this).Position;
        _targetParallaxX = ((pt.X / _lastWidth) - 0.5) * 2.0;  // -1..+1
        _targetParallaxY = ((pt.Y / _lastHeight) - 0.5) * 2.0; // -1..+1
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _targetParallaxX = 0;
        _targetParallaxY = 0;
    }

    private void UpdateRenderingHook()
    {
        bool shouldRun = IsLoaded && Visibility == Visibility.Visible && _isWindowActive;
        if (shouldRun && !_isRenderingHooked)
        {
            CompositionTarget.Rendering += OnCompositionRendering;
            _isRenderingHooked = true;
        }
        else if (!shouldRun && _isRenderingHooked)
        {
            UnhookRendering();
        }
    }

    private void UnhookRendering()
    {
        if (_isRenderingHooked)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _isRenderingHooked = false;
        }
    }

    private void BuildScenePrimitives()
    {
        _skyBrush.GradientStops.Add(new GradientStop { Offset = 0.0 });
        _skyBrush.GradientStops.Add(new GradientStop { Offset = 0.55 });
        _skyBrush.GradientStops.Add(new GradientStop { Offset = 1.0 });
        _skyRect.Fill = _skyBrush;
        SceneCanvas.Children.Add(_skyRect);

        // Deterministic starfield
        var rng = new Random(4207);
        for (int i = 0; i < 36; i++)
        {
            double size = 1.4 + rng.NextDouble() * 2.0;
            var star = new Ellipse
            {
                Width = size,
                Height = size,
                Fill = new SolidColorBrush(Color.FromArgb(230, 238, 246, 255))
            };
            _stars.Add((star, rng.NextDouble(), rng.NextDouble() * 0.58, rng.NextDouble() * Math.PI * 2));
            SceneCanvas.Children.Add(star);
        }

        SceneCanvas.Children.Add(_orbGlow);
        SceneCanvas.Children.Add(_orbBody);

        // 4 diagonal atmospheric light shafts
        for (int i = 0; i < 4; i++)
        {
            var beam = new Polygon { IsHitTestVisible = false };
            _beams.Add(beam);
            SceneCanvas.Children.Add(beam);
        }

        // Far, Mid, Near tree canopy silhouettes
        SceneCanvas.Children.Add(_farCanopy);
        SceneCanvas.Children.Add(_midCanopy);
        SceneCanvas.Children.Add(_nearCanopy);

        // Wildlife silhouettes
        _birdPath.StrokeThickness = 2.0;
        _birdPath.StrokeStartLineCap = PenLineCap.Round;
        _birdPath.StrokeEndLineCap = PenLineCap.Round;
        SceneCanvas.Children.Add(_birdPath);

        _batPath.StrokeThickness = 0;
        SceneCanvas.Children.Add(_batPath);
    }

    private void RebuildGeometry()
    {
        double w = _lastWidth;
        double h = _lastHeight;
        if (w <= 2 || h <= 2)
        {
            return;
        }

        _skyRect.Width = w;
        _skyRect.Height = h;

        foreach ((Ellipse star, double nx, double ny, _) in _stars)
        {
            Canvas.SetLeft(star, nx * w);
            Canvas.SetTop(star, ny * h);
        }

        _farCanopy.Points = BuildPineSilhouette(w, h, baseLineRatio: 0.64, peakScale: 0.16, seed: 11, trees: 18);
        _midCanopy.Points = BuildPineSilhouette(w, h, baseLineRatio: 0.74, peakScale: 0.20, seed: 23, trees: 14);
        _nearCanopy.Points = BuildPineSilhouette(w, h, baseLineRatio: 0.85, peakScale: 0.24, seed: 37, trees: 11);
    }

    private void ApplyPalette(ForestThemePalette p)
    {
        _skyBrush.GradientStops[0].Color = ThemeService.ToUiColor(p.SkyTop);
        _skyBrush.GradientStops[1].Color = ThemeService.ToUiColor(p.SkyMid);
        _skyBrush.GradientStops[2].Color = ThemeService.ToUiColor(p.SkyHorizon);

        _farCanopy.Fill = new SolidColorBrush(ThemeService.ToUiColor(p.CanopyFar));
        _midCanopy.Fill = new SolidColorBrush(ThemeService.ToUiColor(p.CanopyMid));
        _nearCanopy.Fill = new SolidColorBrush(ThemeService.ToUiColor(p.CanopyNear));

        _orbBody.Fill = new SolidColorBrush(ThemeService.ToUiColor(p.CelestialOrbColor));
        var glowBrush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        glowBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = ThemeService.ToUiColor(p.CelestialOrbGlow) });
        glowBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(0, p.CelestialOrbGlow.R, p.CelestialOrbGlow.G, p.CelestialOrbGlow.B) });
        _orbGlow.Fill = glowBrush;

        Color beamTopColor = Color.FromArgb(
            (byte)Math.Clamp(p.LightBeamColor.A * p.LightBeamIntensity, 0, 255),
            p.LightBeamColor.R,
            p.LightBeamColor.G,
            p.LightBeamColor.B);
        Color beamBottomColor = Color.FromArgb(0, p.LightBeamColor.R, p.LightBeamColor.G, p.LightBeamColor.B);

        for (int i = 0; i < _beams.Count; i++)
        {
            var beamBrush = new LinearGradientBrush { StartPoint = new Point(0.2, 0), EndPoint = new Point(0.8, 1) };
            beamBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = beamTopColor });
            beamBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = beamBottomColor });
            _beams[i].Fill = beamBrush;
        }

        _birdPath.Stroke = new SolidColorBrush(ThemeService.ToUiColor(p.CanopyNear));
        _birdPath.Opacity = p.BirdOpacity;

        _batPath.Fill = new SolidColorBrush(ThemeService.ToUiColor(p.CanopyNear));
        _batPath.Opacity = p.BatOpacity;

        UpdateOrbAndBeamsLayout(p.Position);
    }

    private void UpdateOrbAndBeamsLayout(double position)
    {
        double w = _lastWidth;
        double h = _lastHeight;
        if (w <= 2 || h <= 2)
        {
            return;
        }

        // Orb glides from upper-left (Day 0.0) down toward center-horizon (Twilight 0.5) up to upper-right (Night 1.0)
        double orbX = w * (0.18 + 0.64 * position) + _currentParallaxX * 10.0;
        double arcHeight = Math.Abs(position - 0.5) * 2.0; // 1 at 0 & 1, 0 at 0.5
        double orbY = h * (0.48 - 0.30 * arcHeight) + _currentParallaxY * 6.0;

        double orbSize = Math.Clamp(Math.Min(w, h) * 0.14, 28, 72);
        double glowSize = orbSize * 3.2;

        _orbBody.Width = orbSize;
        _orbBody.Height = orbSize;
        Canvas.SetLeft(_orbBody, orbX - orbSize / 2.0);
        Canvas.SetTop(_orbBody, orbY - orbSize / 2.0);

        _orbGlow.Width = glowSize;
        _orbGlow.Height = glowSize;
        Canvas.SetLeft(_orbGlow, orbX - glowSize / 2.0);
        Canvas.SetTop(_orbGlow, orbY - glowSize / 2.0);

        // Diagonal light beams fanning out from the orb across the canopy
        double dirSign = position < 0.5 ? 1.0 : -1.0;
        for (int i = 0; i < _beams.Count; i++)
        {
            double spread = (i - 1.5) * (w * 0.11);
            double topHalf = 10 + i * 4;
            double bottomHalf = 45 + i * 16;
            double bottomX = orbX + spread + dirSign * (w * 0.16);

            _beams[i].Points =
            [
                new Point(orbX - topHalf, orbY),
                new Point(orbX + topHalf, orbY),
                new Point(bottomX + bottomHalf, h),
                new Point(bottomX - bottomHalf, h)
            ];
        }
    }

    private void OnCompositionRendering(object? sender, object e)
    {
        double w = _lastWidth;
        double h = _lastHeight;
        if (w <= 2 || h <= 2)
        {
            return;
        }

        double t = (Stopwatch.GetTimestamp() - _startTick) / (double)Stopwatch.Frequency;
        ForestThemePalette p = ForestThemePaletteEngine.Evaluate(CelestialPosition);

        // Smoothly damp mouse-reactive parallax
        _currentParallaxX += (_targetParallaxX - _currentParallaxX) * 0.12;
        _currentParallaxY += (_targetParallaxY - _currentParallaxY) * 0.12;

        Canvas.SetLeft(_farCanopy, _currentParallaxX * -6.0);
        Canvas.SetTop(_farCanopy, _currentParallaxY * -3.0);

        Canvas.SetLeft(_midCanopy, _currentParallaxX * -13.0);
        Canvas.SetTop(_midCanopy, _currentParallaxY * -6.0);

        Canvas.SetLeft(_nearCanopy, _currentParallaxX * -22.0);
        Canvas.SetTop(_nearCanopy, _currentParallaxY * -9.0);

        UpdateOrbAndBeamsLayout(p.Position);

        // Twinkling stars
        if (p.StarOpacity > 0.01)
        {
            foreach ((Ellipse star, _, _, double phase) in _stars)
            {
                double twinkle = 0.45 + 0.55 * Math.Sin(t * 1.9 + phase);
                star.Opacity = p.StarOpacity * twinkle;
            }
        }
        else
        {
            foreach ((Ellipse star, _, _, _) in _stars)
            {
                star.Opacity = 0;
            }
        }

        // Soaring sunlit bird (periodic left-to-right glide)
        if (p.BirdOpacity > 0.01)
        {
            double progress = (t * 0.065) % 1.25 - 0.12;
            double bx = progress * w;
            double by = h * 0.28 + Math.Sin(t * 1.4) * (h * 0.035);
            double flap = Math.Sin(t * 7.5) * 4.5;

            _birdPath.Data = BuildBirdGeometry(bx, by, scale: 12.0, wingOffset: flap);
        }

        // Gliding moonlit bat (periodic right-to-left swoop)
        if (p.BatOpacity > 0.01)
        {
            double progress = 1.12 - ((t * 0.08 + 0.35) % 1.25);
            double bx = progress * w;
            double by = h * 0.32 + Math.Cos(t * 2.1) * (h * 0.04);
            double flap = Math.Sin(t * 11.0) * 5.0;

            _batPath.Data = BuildBatGeometry(bx, by, scale: 13.0, wingOffset: flap);
        }
    }

    private static PointCollection BuildPineSilhouette(double w, double h, double baseLineRatio, double peakScale, int seed, int trees)
    {
        var pts = new PointCollection { new Point(-40, h + 20) };
        var rng = new Random(seed);
        double step = (w + 80) / trees;

        for (int i = 0; i <= trees; i++)
        {
            double cx = -40 + i * step;
            double treeHeight = h * (peakScale * (0.65 + rng.NextDouble() * 0.65));
            double baseY = h * baseLineRatio;
            double peakY = baseY - treeHeight;

            pts.Add(new Point(cx - step * 0.48, baseY));
            pts.Add(new Point(cx - step * 0.22, peakY + treeHeight * 0.38));
            pts.Add(new Point(cx - step * 0.28, peakY + treeHeight * 0.42));
            pts.Add(new Point(cx, peakY));
            pts.Add(new Point(cx + step * 0.28, peakY + treeHeight * 0.42));
            pts.Add(new Point(cx + step * 0.22, peakY + treeHeight * 0.38));
            pts.Add(new Point(cx + step * 0.48, baseY));
        }

        pts.Add(new Point(w + 40, h + 20));
        return pts;
    }

    private static Geometry BuildBirdGeometry(double x, double y, double scale, double wingOffset)
    {
        var figure = new PathFigure { StartPoint = new Point(x - scale, y - wingOffset), IsClosed = false };
        figure.Segments.Add(new QuadraticBezierSegment
        {
            Point1 = new Point(x - scale * 0.45, y - scale * 0.55 - wingOffset * 0.4),
            Point2 = new Point(x, y)
        });
        figure.Segments.Add(new QuadraticBezierSegment
        {
            Point1 = new Point(x + scale * 0.45, y - scale * 0.55 - wingOffset * 0.4),
            Point2 = new Point(x + scale, y - wingOffset)
        });

        var geom = new PathGeometry();
        geom.Figures.Add(figure);
        return geom;
    }

    private static Geometry BuildBatGeometry(double x, double y, double scale, double wingOffset)
    {
        var figure = new PathFigure { StartPoint = new Point(x, y - 3), IsClosed = true };
        figure.Segments.Add(new QuadraticBezierSegment
        {
            Point1 = new Point(x + scale * 0.55, y - scale * 0.65 + wingOffset),
            Point2 = new Point(x + scale * 1.15, y - 1 + wingOffset)
        });
        figure.Segments.Add(new LineSegment { Point = new Point(x + scale * 0.55, y + 3) });
        figure.Segments.Add(new LineSegment { Point = new Point(x, y + 5) });
        figure.Segments.Add(new LineSegment { Point = new Point(x - scale * 0.55, y + 3) });
        figure.Segments.Add(new LineSegment { Point = new Point(x - scale * 1.15, y - 1 + wingOffset) });
        figure.Segments.Add(new QuadraticBezierSegment
        {
            Point1 = new Point(x - scale * 0.55, y - scale * 0.65 + wingOffset),
            Point2 = new Point(x, y - 3)
        });

        var geom = new PathGeometry();
        geom.Figures.Add(figure);
        return geom;
    }
}
