using Forrest.App.Services;
using Forrest.Core.Theming;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Forrest.App.Views;

public sealed partial class ThemeStudioView : UserControl
{
    private ThemeService? _themeService;
    private bool _suppressSliderCallback;

    public ThemeStudioView()
    {
        InitializeComponent();
    }

    public void BindThemeService(ThemeService themeService)
    {
        if (_themeService is not null)
        {
            _themeService.ThemeChanged -= OnThemeChanged;
        }

        _themeService = themeService;
        _themeService.ThemeChanged += OnThemeChanged;
        SyncFromPalette(_themeService.CurrentPalette);
    }

    public void SetActive(bool active)
    {
        PreviewCanvas.SetWindowActive(active);
    }

    private void OnThemeChanged(object? sender, ForestThemePalette palette)
    {
        DispatcherQueue.TryEnqueue(() => SyncFromPalette(palette));
    }

    private void SyncFromPalette(ForestThemePalette p)
    {
        _suppressSliderCallback = true;
        CelestialSlider.Value = Math.Round(p.Position * 100.0);
        _suppressSliderCallback = false;

        PreviewCanvas.CelestialPosition = p.Position;
        PhaseTitleText.Text = $"{p.PhaseLabel} ({(p.IsDarkMode ? "Dark" : "Light")})";
        PercentageText.Text = $"{Math.Round(p.Position * 100.0):F0}%";

        SwatchBackdrop.Background = new SolidColorBrush(ThemeService.ToUiColor(p.BackdropTint));
        SwatchGlassCard.Background = new SolidColorBrush(ThemeService.ToUiColor(p.CardFill));
        SwatchAccent.Background = new SolidColorBrush(ThemeService.ToUiColor(p.AccentColor));
        SwatchBeam.Background = new SolidColorBrush(ThemeService.ToUiColor(p.LightBeamColor));
        SwatchText.Background = new SolidColorBrush(ThemeService.ToUiColor(p.PrimaryTextColor));

        ThemeColor effectiveCard = ForestThemePaletteEngine.CompositeOver(p.CardFill, p.BackdropTint);
        double ratio = ForestThemePaletteEngine.GetContrastRatio(p.PrimaryTextColor, effectiveCard);
        ContrastReadoutText.Text = $"Text/Glass Contrast: {ratio:F1}:1 (WCAG AA/AAA)";
    }

    private void OnSliderValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSliderCallback || _themeService is null)
        {
            return;
        }

        _themeService.SetPosition(e.NewValue / 100.0, persist: true);
    }

    private void OnPresetDayClicked(object sender, RoutedEventArgs e) => _themeService?.SetPosition(0.05, persist: true);
    private void OnPresetTwilightClicked(object sender, RoutedEventArgs e) => _themeService?.SetPosition(0.50, persist: true);
    private void OnPresetNightClicked(object sender, RoutedEventArgs e) => _themeService?.SetPosition(0.92, persist: true);
}
