using Forrest.Core.Theming;

namespace Forrest.Tests;

public sealed class ForestThemePaletteTests
{
    [Fact]
    public void Evaluate_ClampsOutOfRangePositionsAndHandlesBoundaries()
    {
        ForestThemePalette belowZero = ForestThemePaletteEngine.Evaluate(-1.5);
        ForestThemePalette zero = ForestThemePaletteEngine.Evaluate(0.0);
        ForestThemePalette aboveOne = ForestThemePaletteEngine.Evaluate(2.75);
        ForestThemePalette one = ForestThemePaletteEngine.Evaluate(1.0);
        ForestThemePalette nan = ForestThemePaletteEngine.Evaluate(double.NaN);

        Assert.Equal(0.0, belowZero.Position);
        Assert.Equal(zero, belowZero);

        Assert.Equal(1.0, aboveOne.Position);
        Assert.Equal(one, aboveOne);

        Assert.Equal(1.0, ForestThemePaletteEngine.DefaultPosition);
        Assert.Equal(ForestThemePaletteEngine.DefaultPosition, nan.Position);
        Assert.False(zero.IsDarkMode);
        Assert.True(one.IsDarkMode);

        // Verify true OLED pitch black at 1.0
        Assert.Equal(ThemeColor.FromRgb(0, 0, 0), one.BackdropTint);
        Assert.Equal(ThemeColor.FromRgb(0, 0, 0), one.SkyTop);
        Assert.Equal(ThemeColor.FromRgb(255, 255, 255), one.PrimaryTextColor);
        Assert.InRange(one.CardFill.R, (byte)9, (byte)18);
        Assert.InRange(one.CardFill.G, (byte)9, (byte)18);
        Assert.InRange(one.CardFill.B, (byte)12, (byte)20);
        Assert.True(one.AmbientAuraPrimary.A <= 18);
    }

    [Fact]
    public void Evaluate_LightDarkThresholdAndMonotonicLuminanceTransitionsHold()
    {
        ForestThemePalette day = ForestThemePaletteEngine.Evaluate(0.0);
        ForestThemePalette morning = ForestThemePaletteEngine.Evaluate(0.25);
        ForestThemePalette preThreshold = ForestThemePaletteEngine.Evaluate(0.44);
        ForestThemePalette atThreshold = ForestThemePaletteEngine.Evaluate(0.45);
        ForestThemePalette twilight = ForestThemePaletteEngine.Evaluate(0.50);
        ForestThemePalette evening = ForestThemePaletteEngine.Evaluate(0.75);
        ForestThemePalette night = ForestThemePaletteEngine.Evaluate(1.0);

        Assert.False(day.IsDarkMode);
        Assert.False(morning.IsDarkMode);
        Assert.False(preThreshold.IsDarkMode);
        Assert.True(atThreshold.IsDarkMode);
        Assert.True(twilight.IsDarkMode);
        Assert.True(evening.IsDarkMode);
        Assert.True(night.IsDarkMode);

        // Sky top luminance decreases monotonically from Day -> Twilight -> Night
        double[] skyLuminances =
        [
            ForestThemePaletteEngine.GetRelativeLuminance(day.SkyTop),
            ForestThemePaletteEngine.GetRelativeLuminance(morning.SkyTop),
            ForestThemePaletteEngine.GetRelativeLuminance(twilight.SkyTop),
            ForestThemePaletteEngine.GetRelativeLuminance(evening.SkyTop),
            ForestThemePaletteEngine.GetRelativeLuminance(night.SkyTop)
        ];

        for (int i = 1; i < skyLuminances.Length; i++)
        {
            Assert.True(
                skyLuminances[i] < skyLuminances[i - 1],
                $"Expected monotonic decrease in sky luminance at index {i}: {skyLuminances[i]} < {skyLuminances[i - 1]}.");
        }

        // Stars and bats fade in smoothly while sun rays and birds fade out smoothly
        Assert.True(day.SunRayOpacity > twilight.SunRayOpacity && twilight.SunRayOpacity >= night.SunRayOpacity);
        Assert.True(day.BirdOpacity > twilight.BirdOpacity && night.BirdOpacity == 0.0);
        Assert.True(day.StarOpacity == 0.0 && twilight.StarOpacity > 0.0 && night.StarOpacity > twilight.StarOpacity);
        Assert.True(day.BatOpacity == 0.0 && evening.BatOpacity > 0.0 && night.BatOpacity >= evening.BatOpacity);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.25)]
    [InlineData(0.5)]
    [InlineData(0.75)]
    [InlineData(1.0)]
    public void Evaluate_MaintainsWcagFriendlyContrastAtAllKeyPoints(double position)
    {
        ForestThemePalette palette = ForestThemePaletteEngine.Evaluate(position);

        ThemeColor effectiveCardBg = ForestThemePaletteEngine.CompositeOver(palette.CardFill, palette.BackdropTint);
        ThemeColor effectiveSidebarBg = ForestThemePaletteEngine.CompositeOver(palette.SidebarFill, palette.BackdropTint);

        double primaryOnCard = ForestThemePaletteEngine.GetContrastRatio(palette.PrimaryTextColor, effectiveCardBg);
        double primaryOnSidebar = ForestThemePaletteEngine.GetContrastRatio(palette.PrimaryTextColor, effectiveSidebarBg);
        double secondaryOnCard = ForestThemePaletteEngine.GetContrastRatio(palette.SecondaryTextColor, effectiveCardBg);
        double accentFgOnAccent = ForestThemePaletteEngine.GetContrastRatio(palette.AccentForegroundColor, palette.AccentColor);

        Assert.True(primaryOnCard >= 7.0, $"Primary text on card contrast too low at {position}: {primaryOnCard:F2}");
        Assert.True(primaryOnSidebar >= 7.0, $"Primary text on sidebar contrast too low at {position}: {primaryOnSidebar:F2}");
        Assert.True(secondaryOnCard >= 4.5, $"Secondary text on card contrast too low at {position}: {secondaryOnCard:F2}");
        Assert.True(accentFgOnAccent >= 4.5, $"Accent foreground contrast too low at {position}: {accentFgOnAccent:F2}");
    }
}
