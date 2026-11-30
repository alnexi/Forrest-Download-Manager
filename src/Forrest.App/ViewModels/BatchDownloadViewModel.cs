using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Forrest.Core.Batch;
using Forrest.Core.Models;

namespace Forrest.App.ViewModels;

public sealed class SelectableBatchUrlItem : ObservableObject
{
    private bool _isSelected = true;

    public required string Url { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed partial class BatchDownloadViewModel : ObservableObject
{
    private int _selectedTabIndex;
    private string _templateUrl = "https://example.com/files/part_[001-010].zip";
    private int _expansionModeIndex; // 0 = Inline, 1 = Numeric *, 2 = Alphabetic *
    private int _fromNumber = 1;
    private int _toNumber = 10;
    private int _step = 1;
    private int _zeroPadWidth = 3;
    private string _fromChar = "a";
    private string _toChar = "f";
    private string _patternError = string.Empty;

    private string _clipboardRawText = string.Empty;
    private string _extensionFilterText = string.Empty;

    private Category? _selectedCategory;
    private DownloadQueue? _selectedQueue;
    private string _saveDirectory = string.Empty;

    public BatchDownloadViewModel(
        IReadOnlyList<Category> categories,
        IReadOnlyList<DownloadQueue> queues,
        string? initialClipboardText = null,
        bool preferClipboardTab = false)
    {
        Categories = categories;
        Queues = queues;
        _selectedCategory = categories.FirstOrDefault(c => c.IsDefault) ?? categories.FirstOrDefault();
        _selectedQueue = queues.FirstOrDefault(q => q.IsMainQueue) ?? queues.FirstOrDefault();
        if (_selectedCategory is not null)
        {
            _saveDirectory = _selectedCategory.SaveFolder;
        }

        RefreshPatternPreview();

        if (!string.IsNullOrWhiteSpace(initialClipboardText))
        {
            ClipboardRawText = initialClipboardText;
        }

        if (preferClipboardTab)
        {
            _selectedTabIndex = 1;
        }
    }

    public IReadOnlyList<Category> Categories { get; }
    public IReadOnlyList<DownloadQueue> Queues { get; }
    public ObservableCollection<string> PreviewUrls { get; } = [];
    public ObservableCollection<SelectableBatchUrlItem> ExtractedItems { get; } = [];

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (SetProperty(ref _selectedTabIndex, value))
            {
                OnPropertyChanged(nameof(CanEnqueue));
            }
        }
    }

    public string TemplateUrl
    {
        get => _templateUrl;
        set { if (SetProperty(ref _templateUrl, value)) RefreshPatternPreview(); }
    }

    public int ExpansionModeIndex
    {
        get => _expansionModeIndex;
        set
        {
            if (SetProperty(ref _expansionModeIndex, value))
            {
                OnPropertyChanged(nameof(IsNumericWildcard));
                OnPropertyChanged(nameof(IsAlphabeticWildcard));
                RefreshPatternPreview();
            }
        }
    }

    public bool IsNumericWildcard => _expansionModeIndex == 1;
    public bool IsAlphabeticWildcard => _expansionModeIndex == 2;

    public int FromNumber { get => _fromNumber; set { if (SetProperty(ref _fromNumber, value)) RefreshPatternPreview(); } }
    public int ToNumber { get => _toNumber; set { if (SetProperty(ref _toNumber, value)) RefreshPatternPreview(); } }
    public int Step { get => _step; set { if (SetProperty(ref _step, Math.Max(1, value))) RefreshPatternPreview(); } }
    public int ZeroPadWidth { get => _zeroPadWidth; set { if (SetProperty(ref _zeroPadWidth, Math.Clamp(value, 0, 8))) RefreshPatternPreview(); } }
    public string FromChar { get => _fromChar; set { if (SetProperty(ref _fromChar, value)) RefreshPatternPreview(); } }
    public string ToChar { get => _toChar; set { if (SetProperty(ref _toChar, value)) RefreshPatternPreview(); } }

    public string PatternError
    {
        get => _patternError;
        private set
        {
            if (SetProperty(ref _patternError, value))
            {
                OnPropertyChanged(nameof(HasPatternError));
            }
        }
    }

    public bool HasPatternError => !string.IsNullOrEmpty(_patternError);
    public string PreviewCountLabel => $"{PreviewUrls.Count} URL(s) generated";

    public string ClipboardRawText
    {
        get => _clipboardRawText;
        set { if (SetProperty(ref _clipboardRawText, value)) RefreshClipboardExtraction(); }
    }

    public string ExtensionFilterText
    {
        get => _extensionFilterText;
        set { if (SetProperty(ref _extensionFilterText, value)) RefreshClipboardExtraction(); }
    }

    public Category? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (SetProperty(ref _selectedCategory, value) && value is not null)
            {
                SaveDirectory = value.SaveFolder;
            }
        }
    }

    public DownloadQueue? SelectedQueue
    {
        get => _selectedQueue;
        set => SetProperty(ref _selectedQueue, value);
    }

    public string SaveDirectory
    {
        get => _saveDirectory;
        set => SetProperty(ref _saveDirectory, value);
    }

    public bool CanEnqueue => _selectedTabIndex == 0
        ? PreviewUrls.Count > 0 && !HasPatternError
        : ExtractedItems.Any(i => i.IsSelected);

    public IReadOnlyList<string> GetUrlsToEnqueue() => _selectedTabIndex == 0
        ? PreviewUrls.ToList()
        : ExtractedItems.Where(i => i.IsSelected).Select(i => i.Url).ToList();

    [RelayCommand]
    private void SelectAllClipboard()
    {
        foreach (SelectableBatchUrlItem item in ExtractedItems) item.IsSelected = true;
        OnPropertyChanged(nameof(CanEnqueue));
    }

    [RelayCommand]
    private void SelectNoneClipboard()
    {
        foreach (SelectableBatchUrlItem item in ExtractedItems) item.IsSelected = false;
        OnPropertyChanged(nameof(CanEnqueue));
    }

    [RelayCommand]
    private void ApplyPresetFilter(string extensions) => ExtensionFilterText = extensions;

    private void RefreshPatternPreview()
    {
        PreviewUrls.Clear();
        PatternError = string.Empty;

        try
        {
            IReadOnlyList<string> expanded = _expansionModeIndex switch
            {
                0 => BatchUrlExpander.ExpandInlineRanges(_templateUrl),
                1 => BatchUrlExpander.ExpandPattern(_templateUrl, new BatchExpansionRule
                {
                    Mode = BatchPatternMode.Numeric,
                    FromNumber = _fromNumber,
                    ToNumber = _toNumber,
                    Step = Math.Max(1, _step),
                    ZeroPadWidth = _zeroPadWidth
                }),
                _ => BatchUrlExpander.ExpandPattern(_templateUrl, new BatchExpansionRule
                {
                    Mode = BatchPatternMode.Alphabetic,
                    FromChar = string.IsNullOrWhiteSpace(_fromChar) ? 'a' : _fromChar.Trim()[0],
                    ToChar = string.IsNullOrWhiteSpace(_toChar) ? 'z' : _toChar.Trim()[0]
                })
            };

            foreach (string url in expanded)
            {
                PreviewUrls.Add(url);
            }
        }
        catch (Exception ex)
        {
            PatternError = ex.Message;
        }

        OnPropertyChanged(nameof(PreviewCountLabel));
        OnPropertyChanged(nameof(CanEnqueue));
    }

    private void RefreshClipboardExtraction()
    {
        ExtractedItems.Clear();
        string[]? filters = string.IsNullOrWhiteSpace(_extensionFilterText)
            ? null
            : _extensionFilterText.Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        IReadOnlyList<string> urls = UrlListExtractor.ExtractUrls(_clipboardRawText, filters);
        foreach (string u in urls)
        {
            var item = new SelectableBatchUrlItem { Url = u, IsSelected = true };
            item.PropertyChanged += (_, _) => OnPropertyChanged(nameof(CanEnqueue));
            ExtractedItems.Add(item);
        }

        OnPropertyChanged(nameof(CanEnqueue));
    }
}
