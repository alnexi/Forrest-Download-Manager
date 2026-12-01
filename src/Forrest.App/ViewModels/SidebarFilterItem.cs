using CommunityToolkit.Mvvm.ComponentModel;

namespace Forrest.App.ViewModels;

public enum SidebarFilterKind
{
    All,
    Active,
    Completed,
    Unfinished,
    Category,
    Queue
}

/// <summary>
/// Sidebar navigation row for Status, IDM Category, or Queue filtering.
/// </summary>
public sealed class SidebarFilterItem : ObservableObject
{
    private int _count;
    private bool _isSelected;
    private bool _isQueueActive;

    public required SidebarFilterKind Kind { get; init; }
    public long? EntityId { get; init; }
    public required string Title { get; init; }
    public required string Glyph { get; init; }

    public int Count
    {
        get => _count;
        set
        {
            if (SetProperty(ref _count, value))
            {
                OnPropertyChanged(nameof(HasCount));
            }
        }
    }

    public bool HasCount => _count > 0;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(LabelForeground));
                OnPropertyChanged(nameof(GlyphForeground));
            }
        }
    }

    public bool IsQueueActive
    {
        get => _isQueueActive;
        set => SetProperty(ref _isQueueActive, value);
    }

    public Microsoft.UI.Xaml.Media.Brush LabelForeground => ResolveBrush(
        _isSelected ? "GlassTextPrimaryBrush" : "GlassTextSecondaryBrush",
        _isSelected ? Windows.UI.Color.FromArgb(255, 255, 255, 255) : Windows.UI.Color.FromArgb(255, 161, 161, 166));

    public Microsoft.UI.Xaml.Media.Brush GlyphForeground => ResolveBrush(
        _isSelected ? "GlassTextPrimaryBrush" : "GlassTextMutedBrush",
        _isSelected ? Windows.UI.Color.FromArgb(255, 255, 255, 255) : Windows.UI.Color.FromArgb(255, 110, 110, 115));

    private static Microsoft.UI.Xaml.Media.Brush ResolveBrush(string key, Windows.UI.Color fallback)
    {
        if (Microsoft.UI.Xaml.Application.Current?.Resources is { } res &&
            res.TryGetValue(key, out object? val) &&
            val is Microsoft.UI.Xaml.Media.Brush b)
        {
            return b;
        }

        return new Microsoft.UI.Xaml.Media.SolidColorBrush(fallback);
    }
}
