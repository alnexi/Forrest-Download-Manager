using System.Runtime.InteropServices;
using Forrest.Core.Batch;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;

namespace Forrest.App.Services;

/// <summary>
/// Monitors the Windows clipboard via AddClipboardFormatListener (WM_CLIPBOARDUPDATE) when enabled.
/// </summary>
public sealed class ClipboardMonitorService : IDisposable
{
    private const uint WmClipboardUpdate = 0x031D;

    private readonly ICategoryRepository _categoriesRepo;
    private readonly DispatcherQueue _dispatcher;
    private readonly string _className;
    private readonly WndProcDelegate _wndProc;

    private nint _hwnd;
    private bool _listening;
    private bool _enabled;
    private string? _lastSeenUrl;
    private bool _disposed;

    public ClipboardMonitorService(ICategoryRepository categoriesRepo, DispatcherQueue dispatcher)
    {
        _categoriesRepo = categoriesRepo;
        _dispatcher = dispatcher;
        _className = $"ForrestDM_ClipMon_{Guid.NewGuid():N}";
        _wndProc = WindowProc;

        CreateMessageWindow();
    }

    public event EventHandler<string>? DownloadUrlDetected;

    public bool IsEnabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value || _disposed) return;
            _enabled = value;
            UpdateListenerRegistration();
        }
    }

    public void SuppressNextUrl(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            _lastSeenUrl = url.Trim();
        }
    }

    private void CreateMessageWindow()
    {
        nint hInstance = GetModuleHandleW(null);
        var wc = new WndClassExW
        {
            cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = _className
        };

        RegisterClassExW(ref wc);
        _hwnd = CreateWindowExW(0, _className, "ForrestClipMon", 0, 0, 0, 0, 0, -3 /* HWND_MESSAGE */, 0, hInstance, 0);
    }

    private void UpdateListenerRegistration()
    {
        if (_hwnd == 0) return;

        if (_enabled && !_listening)
        {
            if (AddClipboardFormatListener(_hwnd))
            {
                _listening = true;
            }
        }
        else if (!_enabled && _listening)
        {
            RemoveClipboardFormatListener(_hwnd);
            _listening = false;
        }
    }

    private nint WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WmClipboardUpdate && _enabled && !_disposed)
        {
            _dispatcher.TryEnqueue(async () => await InspectClipboardAsync());
            return 0;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private async Task InspectClipboardAsync()
    {
        if (!_enabled || _disposed) return;

        try
        {
            DataPackageView view = Clipboard.GetContent();
            if (!view.Contains(StandardDataFormats.Text))
            {
                return;
            }

            string text = (await view.GetTextAsync()).Trim();
            if (string.IsNullOrWhiteSpace(text) || text.Contains('\n') || text.Contains(' '))
            {
                return;
            }

            IReadOnlyList<string> urls = UrlListExtractor.ExtractUrls(text);
            if (urls.Count != 1)
            {
                return;
            }

            string url = urls[0];
            if (string.Equals(url, _lastSeenUrl, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            {
                return;
            }

            string ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.');
            if (string.IsNullOrEmpty(ext))
            {
                return;
            }

            IReadOnlyList<Category> categories = await _categoriesRepo.GetAllAsync();
            bool matchesConfiguredExtension = categories
                .Where(c => !c.IsDefault && c.Extensions != "*")
                .SelectMany(c => c.Extensions.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Any(e => string.Equals(e.TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase));

            if (!matchesConfiguredExtension)
            {
                return;
            }

            _lastSeenUrl = url;
            DownloadUrlDetected?.Invoke(this, url);
        }
        catch
        {
            // Clipboard can transiently be locked by another application; ignore safely
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_listening && _hwnd != 0)
        {
            RemoveClipboardFormatListener(_hwnd);
            _listening = false;
        }

        if (_hwnd != 0)
        {
            DestroyWindow(_hwnd);
            _hwnd = 0;
        }

        UnregisterClassW(_className, GetModuleHandleW(null));
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint uMsg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool AddClipboardFormatListener(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(nint hwnd);
}
