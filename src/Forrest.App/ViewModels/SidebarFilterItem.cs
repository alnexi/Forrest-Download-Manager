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
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsQueueActive
    {
        get => _isQueueActive;
        set => SetProperty(ref _isQueueActive, value);
    }
}
