using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Theming;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Forrest.App.Services;

/// <summary>
/// Manages real-time Liquid Glass theme updates from ForestThemePaletteEngine and persists Celestial position.
/// </summary>
public sealed class ThemeService
{
    private readonly ISettingsRepository _settings;
    private readonly Lock _saveLock = new();
    private CancellationTokenSource? _saveDebounceCts;
    private Window? _attachedWindow;

    public ThemeService(ISettingsRepository settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        CurrentPosition = ForestThemePaletteEngine.DefaultPosition;
        CurrentPalette = ForestThemePaletteEngine.Evaluate(CurrentPosition);
    }

    public double CurrentPosition { get; private set; }
    public ForestThemePalette CurrentPalette { get; private set; }

    public event EventHandler<ForestThemePalette>? ThemeChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        string? stored = await _settings
            .GetAsync(SettingKeys.ThemeCelestialPosition, cancellationToken)
            .ConfigureAwait(false);

        string? migrated = await _settings
            .GetAsync(SettingKeys.PitchBlackDefaultApplied, cancellationToken)
            .ConfigureAwait(false);

        double initial = double.TryParse(
            stored,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double parsed)
            ? Math.Clamp(parsed, 0.0, 1.0)
            : ForestThemePaletteEngine.DefaultPosition;

        if (!string.Equals(migrated, "true", StringComparison.OrdinalIgnoreCase))
        {
            if (stored is null || Math.Abs(initial - 0.90) < 0.015)
            {
                initial = ForestThemePaletteEngine.DefaultPosition;
                await _settings.SetAsync(
                    SettingKeys.ThemeCelestialPosition,
                    initial.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                    cancellationToken).ConfigureAwait(false);
            }

            await _settings.SetAsync(SettingKeys.PitchBlackDefaultApplied, "true", cancellationToken).ConfigureAwait(false);
        }

        SetPosition(initial, persist: false);
    }

    public void AttachWindow(Window window)
    {
        _attachedWindow = window;
        ApplyToWindowAndResources(CurrentPalette);
    }

    public void SetPosition(double position, bool persist = true)
    {
        double clamped = double.IsNaN(position) ? ForestThemePaletteEngine.DefaultPosition : Math.Clamp(position, 0.0, 1.0);
        CurrentPosition = clamped;
        ForestThemePalette palette = ForestThemePaletteEngine.Evaluate(clamped);
        CurrentPalette = palette;

        if (_attachedWindow is not null && _attachedWindow.DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(() => ApplyToWindowAndResources(palette));
        }
        else
        {
            ApplyToWindowAndResources(palette);
        }

        ThemeChanged?.Invoke(this, palette);

        if (persist)
        {
            SchedulePersist(clamped);
        }
    }

    private void ApplyToWindowAndResources(ForestThemePalette p)
    {
        ResourceDictionary? res = Application.Current?.Resources;
        if (res is not null)
        {
            SetSolidBrush(res, "GlassBackdropBrush", p.BackdropTint);
            SetSolidBrush(res, "GlassSidebarBrush", p.SidebarFill);
            SetSolidBrush(res, "GlassCommandBarBrush", p.CommandBarFill);
            SetSolidBrush(res, "GlassCardBrush", p.CardFill);
            SetSolidBrush(res, "GlassCardHoverBrush", p.CardHoverFill);
            SetSolidBrush(res, "GlassCardSelectedBrush", p.CardSelectedFill);
            SetSolidBrush(res, "GlassInspectorBrush", p.InspectorFill);
            SetSolidBrush(res, "GlassDialogBrush", p.DialogFill);
            SetSolidBrush(res, "GlassDividerBrush", p.DividerColor);

            SetSolidBrush(res, "GlassAccentBrush", p.AccentColor);
            SetSolidBrush(res, "GlassAccentHoverBrush", p.AccentHoverColor);
            SetSolidBrush(res, "GlassAccentGlowBrush", p.AccentGlowColor);
            SetSolidBrush(res, "GlassAccentForegroundBrush", p.AccentForegroundColor);

            SetSolidBrush(res, "GlassTextPrimaryBrush", p.PrimaryTextColor);
            SetSolidBrush(res, "GlassTextSecondaryBrush", p.SecondaryTextColor);
            SetSolidBrush(res, "GlassTextMutedBrush", p.MutedTextColor);

            SetSolidBrush(res, "GlassSuccessBrush", p.SuccessColor);
            SetSolidBrush(res, "GlassWarningBrush", p.WarningColor);
            SetSolidBrush(res, "GlassDangerBrush", p.DangerColor);

            SetSolidBrush(res, "AccentFillColorDefaultBrush", p.AccentColor);
            SetSolidBrush(res, "AccentFillColorSecondaryBrush", p.AccentHoverColor);
            SetSolidBrush(res, "AccentTextFillColorPrimaryBrush", p.AccentColor);
            SetSolidBrush(res, "TextOnAccentFillColorPrimaryBrush", p.AccentForegroundColor);
            SetSolidBrush(res, "SystemControlHighlightAccentBrush", p.AccentColor);
            SetSolidBrush(res, "SystemControlForegroundAccentBrush", p.AccentColor);
            SetSolidBrush(res, "AccentButtonBackground", p.AccentColor);
            SetSolidBrush(res, "AccentButtonBackgroundPointerOver", p.AccentHoverColor);
            SetSolidBrush(res, "AccentButtonForeground", p.AccentForegroundColor);
            SetSolidBrush(res, "AccentButtonForegroundPointerOver", p.AccentForegroundColor);

            if (res.TryGetValue("GlassSpecularRimBrush", out object? rimObj) && rimObj is LinearGradientBrush rimBrush &&
                rimBrush.GradientStops.Count >= 3)
            {
                rimBrush.GradientStops[0].Color = ToUiColor(p.SpecularRimColor);
                rimBrush.GradientStops[1].Color = ToUiColor(p.SpecularRimColor.WithAlpha((byte)(p.SpecularRimColor.A / 2)));
                rimBrush.GradientStops[2].Color = ToUiColor(p.SpecularRimFadeColor);
            }
        }

        if (_attachedWindow is not null)
        {
            if (_attachedWindow.Content is FrameworkElement root)
            {
                root.RequestedTheme = p.IsDarkMode ? ElementTheme.Dark : ElementTheme.Light;
            }

            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                AppWindowTitleBar titleBar = _attachedWindow.AppWindow.TitleBar;
                titleBar.ButtonBackgroundColor = Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
                titleBar.ButtonForegroundColor = ToUiColor(p.PrimaryTextColor);
                titleBar.ButtonHoverForegroundColor = ToUiColor(p.PrimaryTextColor);
                titleBar.ButtonHoverBackgroundColor = p.IsDarkMode
                    ? Color.FromArgb(30, 255, 255, 255)
                    : Color.FromArgb(24, 0, 0, 0);
                titleBar.ButtonPressedBackgroundColor = p.IsDarkMode
                    ? Color.FromArgb(48, 255, 255, 255)
                    : Color.FromArgb(38, 0, 0, 0);
                titleBar.ButtonInactiveForegroundColor = ToUiColor(p.MutedTextColor);
            }
        }
    }

    private void SchedulePersist(double position)
    {
        CancellationTokenSource cts;
        lock (_saveLock)
        {
            _saveDebounceCts?.Cancel();
            _saveDebounceCts?.Dispose();
            _saveDebounceCts = new CancellationTokenSource();
            cts = _saveDebounceCts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, cts.Token).ConfigureAwait(false);
                await _settings.SetAsync(
                    SettingKeys.ThemeCelestialPosition,
                    position.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                    cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Newer slider update superseded this save
            }
            catch
            {
                // Non-fatal persistence error
            }
        }, CancellationToken.None);
    }

    private static void SetSolidBrush(ResourceDictionary res, string key, ThemeColor color)
    {
        if (res.TryGetValue(key, out object? existing) && existing is SolidColorBrush brush)
        {
            brush.Color = ToUiColor(color);
        }
        else
        {
            res[key] = new SolidColorBrush(ToUiColor(color));
        }
    }

    public static Color ToUiColor(ThemeColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);
}
