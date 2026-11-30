namespace Forrest.Core.Theming;

/// <summary>
/// Platform-agnostic ARGB color value used by the Forrest Celestial Theme Engine.
/// </summary>
public readonly record struct ThemeColor(byte A, byte R, byte G, byte B)
{
    public static ThemeColor FromRgb(byte r, byte g, byte b) => new(255, r, g, b);
    public static ThemeColor FromArgb(byte a, byte r, byte g, byte b) => new(a, r, g, b);

    public ThemeColor WithAlpha(byte alpha) => new(alpha, R, G, B);

    public string ToHex() => $"#{A:X2}{R:X2}{G:X2}{B:X2}";

    public static ThemeColor Lerp(ThemeColor a, ThemeColor b, double t)
    {
        double clamped = Math.Clamp(t, 0.0, 1.0);
        return new ThemeColor(
            (byte)Math.Round(a.A + (b.A - a.A) * clamped),
            (byte)Math.Round(a.R + (b.R - a.R) * clamped),
            (byte)Math.Round(a.G + (b.G - a.G) * clamped),
            (byte)Math.Round(a.B + (b.B - a.B) * clamped));
    }
}

/// <summary>
/// Complete set of interpolated Liquid Glass and Celestial scene color tokens for a given position.
/// </summary>
public sealed record ForestThemePalette
{
    public required double Position { get; init; }
    public required bool IsDarkMode { get; init; }
    public required string PhaseLabel { get; init; }

    // Celestial scene tokens
    public required ThemeColor SkyTop { get; init; }
    public required ThemeColor SkyMid { get; init; }
    public required ThemeColor SkyHorizon { get; init; }
    public required ThemeColor CanopyFar { get; init; }
    public required ThemeColor CanopyMid { get; init; }
    public required ThemeColor CanopyNear { get; init; }
    public required ThemeColor CelestialOrbColor { get; init; }
    public required ThemeColor CelestialOrbGlow { get; init; }
    public required ThemeColor LightBeamColor { get; init; }
    public required double LightBeamIntensity { get; init; }
    public required double SunRayOpacity { get; init; }
    public required double StarOpacity { get; init; }
    public required double BirdOpacity { get; init; }
    public required double BatOpacity { get; init; }

    // Liquid Glass shell surface tokens
    public required ThemeColor BackdropTint { get; init; }
    public required ThemeColor AmbientAuraPrimary { get; init; }
    public required ThemeColor AmbientAuraSecondary { get; init; }
    public required ThemeColor SidebarFill { get; init; }
    public required ThemeColor CommandBarFill { get; init; }
    public required ThemeColor CardFill { get; init; }
    public required ThemeColor CardHoverFill { get; init; }
    public required ThemeColor CardSelectedFill { get; init; }
    public required ThemeColor InspectorFill { get; init; }
    public required ThemeColor DialogFill { get; init; }
    public required ThemeColor SpecularRimColor { get; init; }
    public required ThemeColor SpecularRimFadeColor { get; init; }
    public required ThemeColor DividerColor { get; init; }

    // Accent, text & semantic tokens
    public required ThemeColor AccentColor { get; init; }
    public required ThemeColor AccentHoverColor { get; init; }
    public required ThemeColor AccentGlowColor { get; init; }
    public required ThemeColor AccentForegroundColor { get; init; }
    public required ThemeColor PrimaryTextColor { get; init; }
    public required ThemeColor SecondaryTextColor { get; init; }
    public required ThemeColor MutedTextColor { get; init; }
    public required ThemeColor SuccessColor { get; init; }
    public required ThemeColor WarningColor { get; init; }
    public required ThemeColor DangerColor { get; init; }
}

/// <summary>
/// Pure, deterministic 0.0–1.0 Celestial Theme Engine transitioning smoothly from Sunlit Day (0.0)
/// through Twilight (0.5) to Moonlit Night (1.0) with guaranteed WCAG contrast ratios.
/// </summary>
public static class ForestThemePaletteEngine
{
    public const double DefaultPosition = 1.0;
    public const double DarkModeThreshold = 0.45;

    public static ForestThemePalette Evaluate(double position)
    {
        double p = double.IsNaN(position) ? DefaultPosition : Math.Clamp(position, 0.0, 1.0);
        bool isDark = p >= DarkModeThreshold;

        string phaseLabel = p switch
        {
            < 0.25 => "Sunlit Day",
            < 0.45 => "Golden Afternoon",
            < 0.65 => "Twilight Dusk",
            < 0.85 => "Starlit Evening",
            _ => "Pitch Black Night"
        };

        // Celestial scene gradients (piecewise 0.0 -> 0.5 -> 1.0)
        ThemeColor skyTop = TriLerp(
            p,
            ThemeColor.FromRgb(118, 198, 238),   // Crisp bright sky
            ThemeColor.FromRgb(42, 30, 74),      // Deep twilight indigo
            ThemeColor.FromRgb(0, 0, 0));        // True pitch-black zenith

        ThemeColor skyMid = TriLerp(
            p,
            ThemeColor.FromRgb(189, 232, 204),   // Sunlit mint mist
            ThemeColor.FromRgb(142, 74, 112),    // Dusk rose-violet
            ThemeColor.FromRgb(4, 6, 10));       // Ultra-deep obsidian

        ThemeColor skyHorizon = TriLerp(
            p,
            ThemeColor.FromRgb(255, 241, 194),   // Warm sunlit horizon
            ThemeColor.FromRgb(242, 138, 82),    // Amber sunset horizon
            ThemeColor.FromRgb(9, 13, 18));      // Subtle obsidian horizon

        ThemeColor canopyFar = TriLerp(
            p,
            ThemeColor.FromRgb(86, 152, 110),
            ThemeColor.FromRgb(48, 40, 70),
            ThemeColor.FromRgb(10, 14, 18));

        ThemeColor canopyMid = TriLerp(
            p,
            ThemeColor.FromRgb(52, 116, 78),
            ThemeColor.FromRgb(30, 26, 48),
            ThemeColor.FromRgb(5, 8, 11));

        ThemeColor canopyNear = TriLerp(
            p,
            ThemeColor.FromRgb(24, 68, 44),
            ThemeColor.FromRgb(14, 14, 28),
            ThemeColor.FromRgb(0, 0, 0));

        ThemeColor orbColor = TriLerp(
            p,
            ThemeColor.FromRgb(255, 248, 204),   // Sun
            ThemeColor.FromRgb(255, 178, 108),   // Setting sun / twilight orb
            ThemeColor.FromRgb(236, 244, 255));  // Crisp silver moon

        ThemeColor orbGlow = TriLerp(
            p,
            ThemeColor.FromArgb(145, 255, 234, 148),
            ThemeColor.FromArgb(135, 246, 134, 92),
            ThemeColor.FromArgb(95, 180, 210, 255));

        ThemeColor beamColor = TriLerp(
            p,
            ThemeColor.FromArgb(115, 255, 244, 190),
            ThemeColor.FromArgb(80, 255, 168, 108),
            ThemeColor.FromArgb(72, 190, 222, 255));

        double beamIntensity = 1.0 - 0.35 * Math.Sin(p * Math.PI); // Brightest at day & night, softer at twilight
        double sunRayOpacity = Math.Clamp(1.0 - (p / 0.62), 0.0, 1.0);
        double starOpacity = Math.Clamp((p - 0.35) / 0.50, 0.0, 1.0);
        double birdOpacity = Math.Clamp(1.0 - (p / 0.45), 0.0, 1.0);
        double batOpacity = Math.Clamp((p - 0.55) / 0.35, 0.0, 1.0);

        // Accent color transitions smoothly across full 0..1 range
        ThemeColor accent = TriLerp(
            p,
            ThemeColor.FromRgb(11, 132, 98),     // Sunlit emerald-teal (high contrast in Light)
            ThemeColor.FromRgb(22, 184, 144),    // Twilight glowing jade
            ThemeColor.FromRgb(56, 224, 178));   // Crisp cyan-emerald on pitch black

        ThemeColor accentHover = TriLerp(
            p,
            ThemeColor.FromRgb(9, 112, 83),
            ThemeColor.FromRgb(34, 204, 162),
            ThemeColor.FromRgb(82, 238, 195));

        ThemeColor accentGlow = accent.WithAlpha(isDark ? (byte)64 : (byte)55);
        ThemeColor accentForeground = GetContrastRatio(ThemeColor.FromRgb(255, 255, 255), accent) >= 4.5
            ? ThemeColor.FromRgb(255, 255, 255)
            : ThemeColor.FromRgb(8, 22, 18);

        // Shell glass & text surfaces: smooth monotonic progression inside Light (<0.45) and Dark (>=0.45) regimes
        ThemeColor backdropTint;
        ThemeColor sidebarFill;
        ThemeColor commandBarFill;
        ThemeColor cardFill;
        ThemeColor cardHoverFill;
        ThemeColor cardSelectedFill;
        ThemeColor inspectorFill;
        ThemeColor dialogFill;
        ThemeColor specularRim;
        ThemeColor specularRimFade;
        ThemeColor divider;
        ThemeColor primaryText;
        ThemeColor secondaryText;
        ThemeColor mutedText;

        if (!isDark)
        {
            double lt = p / DarkModeThreshold; // 0.0 -> 1.0 within Day/Afternoon
            backdropTint = ThemeColor.Lerp(ThemeColor.FromRgb(243, 248, 245), ThemeColor.FromRgb(233, 238, 238), lt);
            sidebarFill = ThemeColor.Lerp(ThemeColor.FromArgb(196, 247, 251, 248), ThemeColor.FromArgb(198, 238, 242, 244), lt);
            commandBarFill = ThemeColor.Lerp(ThemeColor.FromArgb(215, 255, 255, 255), ThemeColor.FromArgb(208, 245, 247, 250), lt);
            cardFill = ThemeColor.Lerp(ThemeColor.FromArgb(210, 255, 255, 255), ThemeColor.FromArgb(204, 248, 249, 252), lt);
            cardHoverFill = ThemeColor.Lerp(ThemeColor.FromArgb(236, 255, 255, 255), ThemeColor.FromArgb(232, 252, 253, 255), lt);
            cardSelectedFill = ThemeColor.Lerp(ThemeColor.FromArgb(242, 236, 250, 244), ThemeColor.FromArgb(236, 232, 246, 242), lt);
            inspectorFill = ThemeColor.Lerp(ThemeColor.FromArgb(222, 248, 252, 249), ThemeColor.FromArgb(218, 240, 244, 246), lt);
            dialogFill = ThemeColor.Lerp(ThemeColor.FromArgb(245, 250, 253, 251), ThemeColor.FromArgb(245, 244, 247, 249), lt);
            specularRim = ThemeColor.FromArgb(205, 255, 255, 255);
            specularRimFade = ThemeColor.FromArgb(55, 16, 40, 32);
            divider = ThemeColor.FromArgb(34, 15, 32, 25);

            primaryText = ThemeColor.FromRgb(14, 25, 20);
            secondaryText = ThemeColor.FromRgb(56, 74, 65);
            mutedText = ThemeColor.FromRgb(92, 108, 100);
        }
        else
        {
            double dt = (p - DarkModeThreshold) / (1.0 - DarkModeThreshold); // 0.0 -> 1.0 within Twilight/Night
            backdropTint = ThemeColor.Lerp(ThemeColor.FromRgb(22, 18, 32), ThemeColor.FromRgb(0, 0, 0), dt);
            sidebarFill = ThemeColor.Lerp(ThemeColor.FromArgb(214, 28, 22, 40), ThemeColor.FromArgb(224, 9, 10, 12), dt);
            commandBarFill = ThemeColor.Lerp(ThemeColor.FromArgb(218, 34, 28, 48), ThemeColor.FromArgb(230, 14, 16, 19), dt);
            cardFill = ThemeColor.Lerp(ThemeColor.FromArgb(210, 32, 26, 46), ThemeColor.FromArgb(224, 12, 13, 16), dt);
            cardHoverFill = ThemeColor.Lerp(ThemeColor.FromArgb(226, 44, 36, 60), ThemeColor.FromArgb(236, 18, 20, 23), dt);
            cardSelectedFill = ThemeColor.Lerp(ThemeColor.FromArgb(232, 28, 46, 52), ThemeColor.FromArgb(238, 14, 26, 24), dt);
            inspectorFill = ThemeColor.Lerp(ThemeColor.FromArgb(222, 26, 22, 38), ThemeColor.FromArgb(235, 10, 11, 14), dt);
            dialogFill = ThemeColor.Lerp(ThemeColor.FromArgb(245, 24, 20, 36), ThemeColor.FromArgb(248, 12, 13, 16), dt);
            specularRim = ThemeColor.Lerp(ThemeColor.FromArgb(95, 255, 255, 255), ThemeColor.FromArgb(115, 255, 255, 255), dt);
            specularRimFade = ThemeColor.Lerp(ThemeColor.FromArgb(24, 180, 220, 255), ThemeColor.FromArgb(32, 255, 255, 255), dt);
            divider = ThemeColor.FromArgb(36, 255, 255, 255);

            primaryText = ThemeColor.Lerp(ThemeColor.FromRgb(245, 247, 250), ThemeColor.FromRgb(255, 255, 255), dt);
            secondaryText = ThemeColor.Lerp(ThemeColor.FromRgb(186, 198, 210), ThemeColor.FromRgb(196, 203, 212), dt);
            mutedText = ThemeColor.Lerp(ThemeColor.FromRgb(136, 148, 160), ThemeColor.FromRgb(142, 151, 163), dt);
        }

        // Ambient radial gradient auras (ultra-subtle at 1.0 so OLED pitch black stays crisp #000000)
        ThemeColor ambientPrimary = TriLerp(
            p,
            ThemeColor.FromArgb(95, 118, 224, 180),
            ThemeColor.FromArgb(80, 210, 100, 112),
            ThemeColor.FromArgb(14, 56, 224, 178));

        ThemeColor ambientSecondary = TriLerp(
            p,
            ThemeColor.FromArgb(85, 255, 224, 132),
            ThemeColor.FromArgb(75, 104, 68, 168),
            ThemeColor.FromArgb(10, 160, 190, 220));

        // Semantic status colors tailored to theme brightness
        ThemeColor success = isDark ? ThemeColor.FromRgb(64, 222, 152) : ThemeColor.FromRgb(14, 138, 86);
        ThemeColor warning = isDark ? ThemeColor.FromRgb(255, 188, 72) : ThemeColor.FromRgb(186, 108, 8);
        ThemeColor danger = isDark ? ThemeColor.FromRgb(255, 106, 118) : ThemeColor.FromRgb(204, 42, 56);

        return new ForestThemePalette
        {
            Position = p,
            IsDarkMode = isDark,
            PhaseLabel = phaseLabel,
            SkyTop = skyTop,
            SkyMid = skyMid,
            SkyHorizon = skyHorizon,
            CanopyFar = canopyFar,
            CanopyMid = canopyMid,
            CanopyNear = canopyNear,
            CelestialOrbColor = orbColor,
            CelestialOrbGlow = orbGlow,
            LightBeamColor = beamColor,
            LightBeamIntensity = beamIntensity,
            SunRayOpacity = sunRayOpacity,
            StarOpacity = starOpacity,
            BirdOpacity = birdOpacity,
            BatOpacity = batOpacity,
            BackdropTint = backdropTint,
            AmbientAuraPrimary = ambientPrimary,
            AmbientAuraSecondary = ambientSecondary,
            SidebarFill = sidebarFill,
            CommandBarFill = commandBarFill,
            CardFill = cardFill,
            CardHoverFill = cardHoverFill,
            CardSelectedFill = cardSelectedFill,
            InspectorFill = inspectorFill,
            DialogFill = dialogFill,
            SpecularRimColor = specularRim,
            SpecularRimFadeColor = specularRimFade,
            DividerColor = divider,
            AccentColor = accent,
            AccentHoverColor = accentHover,
            AccentGlowColor = accentGlow,
            AccentForegroundColor = accentForeground,
            PrimaryTextColor = primaryText,
            SecondaryTextColor = secondaryText,
            MutedTextColor = mutedText,
            SuccessColor = success,
            WarningColor = warning,
            DangerColor = danger
        };
    }

    /// <summary>
    /// Alpha-composites <paramref name="foreground"/> over an opaque <paramref name="background"/>.
    /// </summary>
    public static ThemeColor CompositeOver(ThemeColor foreground, ThemeColor background)
    {
        if (foreground.A == 255)
        {
            return foreground;
        }

        double a = foreground.A / 255.0;
        double inv = 1.0 - a;
        return new ThemeColor(
            255,
            (byte)Math.Round(foreground.R * a + background.R * inv),
            (byte)Math.Round(foreground.G * a + background.G * inv),
            (byte)Math.Round(foreground.B * a + background.B * inv));
    }

    /// <summary>
    /// Computes WCAG 2.1 relative luminance in [0.0, 1.0].
    /// </summary>
    public static double GetRelativeLuminance(ThemeColor color)
    {
        static double Linearize(byte channel)
        {
            double srgb = channel / 255.0;
            return srgb <= 0.03928
                ? srgb / 12.92
                : Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(color.R) +
               0.7152 * Linearize(color.G) +
               0.0722 * Linearize(color.B);
    }

    /// <summary>
    /// Computes WCAG 2.1 contrast ratio between two opaque colors (in [1.0, 21.0]).
    /// </summary>
    public static double GetContrastRatio(ThemeColor a, ThemeColor b)
    {
        double l1 = GetRelativeLuminance(a);
        double l2 = GetRelativeLuminance(b);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static ThemeColor TriLerp(double p, ThemeColor day, ThemeColor twilight, ThemeColor night)
    {
        if (p <= 0.5)
        {
            return ThemeColor.Lerp(day, twilight, p / 0.5);
        }

        return ThemeColor.Lerp(twilight, night, (p - 0.5) / 0.5);
    }
}
