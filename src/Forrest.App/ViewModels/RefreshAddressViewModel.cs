using CommunityToolkit.Mvvm.ComponentModel;
using Forrest.Core.Models;

namespace Forrest.App.ViewModels;

/// <summary>
/// ViewModel backing the Refresh Download Address modal for expired or broken URLs.
/// </summary>
public sealed class RefreshAddressViewModel : ObservableObject
{
    private string _newUrl = string.Empty;
    private string _referer = string.Empty;
    private string _cookiesText = string.Empty;
    private string? _errorMessage;

    public RefreshAddressViewModel(DownloadItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        DownloadId = item.Id;
        FileName = item.FileName;
        OriginalUrl = item.Url;
        ProgressSummary = item.TotalBytes is > 0
            ? $"{Formatters.FormatBytes(item.DownloadedBytes)} / {Formatters.FormatBytes(item.TotalBytes.Value)} preserved on disk"
            : $"{Formatters.FormatBytes(item.DownloadedBytes)} preserved on disk";
        _newUrl = item.Url;
        _referer = item.Referer ?? string.Empty;
    }

    public Guid DownloadId { get; }
    public string FileName { get; }
    public string OriginalUrl { get; }
    public string ProgressSummary { get; }

    public string NewUrl
    {
        get => _newUrl;
        set
        {
            if (SetProperty(ref _newUrl, value))
            {
                ErrorMessage = null;
                OnPropertyChanged(nameof(CanRefresh));
            }
        }
    }

    public string Referer
    {
        get => _referer;
        set => SetProperty(ref _referer, value);
    }

    public string CookiesText
    {
        get => _cookiesText;
        set => SetProperty(ref _cookiesText, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }

    public bool CanRefresh =>
        !string.IsNullOrWhiteSpace(_newUrl) &&
        Uri.TryCreate(_newUrl.Trim(), UriKind.Absolute, out Uri? u) &&
        u.Scheme is "http" or "https" or "ftp";

    public DownloadRequestOptions? BuildUpdatedOptions()
    {
        if (string.IsNullOrWhiteSpace(_referer) && string.IsNullOrWhiteSpace(_cookiesText))
        {
            return null;
        }

        Dictionary<string, string>? cookies = null;
        if (!string.IsNullOrWhiteSpace(_cookiesText))
        {
            cookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string pair in _cookiesText.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0)
                {
                    cookies[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
                }
            }
        }

        return new DownloadRequestOptions
        {
            Referer = string.IsNullOrWhiteSpace(_referer) ? null : _referer.Trim(),
            Cookies = cookies
        };
    }
}
