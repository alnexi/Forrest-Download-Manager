using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Forrest.Core.Engine;
using Forrest.Core.Ipc;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Security;
using Microsoft.Win32;
using Windows.ApplicationModel.DataTransfer;

namespace Forrest.App.ViewModels;

public sealed class BrowserRegistrationStatusItem
{
    public required string BrowserName { get; init; }
    public required bool IsRegistered { get; init; }
    public bool IsNotRegistered => !IsRegistered;
    public string StatusLabel => IsRegistered ? "Registered" : "Not Registered";
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private const string StartupRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "ForrestDownloadManager";

    private readonly ISettingsRepository _settings;
    private readonly ICategoryRepository _categoriesRepo;
    private readonly ISiteLoginRepository _siteLoginsRepo;
    private readonly ISecretProtector _secretProtector;
    private readonly DownloadManager _downloadManager;
    private readonly BrowserHostRegistrationService _browserRegistration;

    // General & Behavior
    private string _defaultDownloadRoot = string.Empty;
    private bool _launchAtStartup;
    private bool _minimizeToTrayOnClose;
    private bool _showDropTargetOnStartup;
    private bool _autoMonitorClipboard;

    // Connections & Speed
    private int _defaultMaxConnections = 8;
    private int _maxConcurrentDownloads = 4;
    private double _globalSpeedLimitKbps;
    private int _defaultRetryAttempts = 10;
    private int _retryBaseDelaySeconds = 2;
    private bool _autoVerifySha256 = true;

    // Categories CRUD
    private Category? _selectedCategory;
    private string _categoryName = string.Empty;
    private string _categoryExtensions = string.Empty;
    private string _categorySaveFolder = string.Empty;

    // Proxy & Network
    private ProxyType _proxyType = ProxyType.System;
    private string _proxyHost = string.Empty;
    private string _proxyPortText = string.Empty;
    private string _proxyUsername = string.Empty;
    private string _proxyPassword = string.Empty;
    private string _defaultUserAgent = string.Empty;

    // Site Logins CRUD
    private SiteLogin? _selectedSiteLogin;
    private string _loginHostPattern = string.Empty;
    private string _loginUsername = string.Empty;
    private string _loginPassword = string.Empty;
    private SiteAuthType _loginAuthType = SiteAuthType.Basic;

    // Antivirus
    private bool _antivirusEnabled;
    private string _antivirusExecutablePath = string.Empty;
    private string _antivirusArgumentsTemplate = string.Empty;

    // Browser Integration
    private string _additionalChromiumExtensionIds = string.Empty;
    private string _browserIntegrationMessage = string.Empty;

    private string _statusMessage = string.Empty;

    public SettingsViewModel(
        ISettingsRepository settings,
        ICategoryRepository categoriesRepo,
        ISiteLoginRepository siteLoginsRepo,
        ISecretProtector secretProtector,
        DownloadManager downloadManager,
        BrowserHostRegistrationService browserRegistration)
    {
        _settings = settings;
        _categoriesRepo = categoriesRepo;
        _siteLoginsRepo = siteLoginsRepo;
        _secretProtector = secretProtector;
        _downloadManager = downloadManager;
        _browserRegistration = browserRegistration;
    }

    public ObservableCollection<Category> Categories { get; } = [];
    public ObservableCollection<SiteLogin> SiteLogins { get; } = [];
    public ObservableCollection<BrowserRegistrationStatusItem> BrowserHostStatuses { get; } = [];

    public string DefaultExtensionId => BrowserHostRegistrationService.DefaultChromiumExtensionId;

    public IReadOnlyList<ProxyType> ProxyTypes { get; } =
        [ProxyType.System, ProxyType.None, ProxyType.Http, ProxyType.Https, ProxyType.Socks5];

    public IReadOnlyList<SiteAuthType> AuthTypes { get; } =
        [SiteAuthType.Basic, SiteAuthType.Digest, SiteAuthType.FormCookie];

    public event EventHandler? SettingsApplied;

    public string DefaultDownloadRoot { get => _defaultDownloadRoot; set => SetProperty(ref _defaultDownloadRoot, value); }
    public bool LaunchAtStartup { get => _launchAtStartup; set => SetProperty(ref _launchAtStartup, value); }
    public bool MinimizeToTrayOnClose { get => _minimizeToTrayOnClose; set => SetProperty(ref _minimizeToTrayOnClose, value); }
    public bool ShowDropTargetOnStartup { get => _showDropTargetOnStartup; set => SetProperty(ref _showDropTargetOnStartup, value); }
    public bool AutoMonitorClipboard { get => _autoMonitorClipboard; set => SetProperty(ref _autoMonitorClipboard, value); }

    public int DefaultMaxConnections { get => _defaultMaxConnections; set => SetProperty(ref _defaultMaxConnections, Math.Clamp(value, 1, 32)); }
    public int MaxConcurrentDownloads { get => _maxConcurrentDownloads; set => SetProperty(ref _maxConcurrentDownloads, Math.Clamp(value, 1, 16)); }
    public double GlobalSpeedLimitKbps
    {
        get => _globalSpeedLimitKbps;
        set => SetProperty(ref _globalSpeedLimitKbps, double.IsNaN(value) || double.IsInfinity(value) || value < 0 ? 0 : Math.Round(value));
    }
    public int DefaultRetryAttempts { get => _defaultRetryAttempts; set => SetProperty(ref _defaultRetryAttempts, Math.Clamp(value, 0, 50)); }
    public int RetryBaseDelaySeconds { get => _retryBaseDelaySeconds; set => SetProperty(ref _retryBaseDelaySeconds, Math.Clamp(value, 1, 60)); }
    public bool AutoVerifySha256 { get => _autoVerifySha256; set => SetProperty(ref _autoVerifySha256, value); }

    public Category? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (SetProperty(ref _selectedCategory, value))
            {
                if (value is not null)
                {
                    CategoryName = value.Name;
                    CategoryExtensions = value.Extensions;
                    CategorySaveFolder = value.SaveFolder;
                }
                OnPropertyChanged(nameof(CanDeleteSelectedCategory));
            }
        }
    }

    public bool CanDeleteSelectedCategory => _selectedCategory is not null && !_selectedCategory.IsDefault;
    public string CategoryName { get => _categoryName; set => SetProperty(ref _categoryName, value); }
    public string CategoryExtensions { get => _categoryExtensions; set => SetProperty(ref _categoryExtensions, value); }
    public string CategorySaveFolder { get => _categorySaveFolder; set => SetProperty(ref _categorySaveFolder, value); }

    public ProxyType ProxyType
    {
        get => _proxyType;
        set
        {
            if (SetProperty(ref _proxyType, value))
            {
                OnPropertyChanged(nameof(RequiresProxyHost));
            }
        }
    }

    public bool RequiresProxyHost => _proxyType is ProxyType.Http or ProxyType.Https or ProxyType.Socks5;
    public string ProxyHost { get => _proxyHost; set => SetProperty(ref _proxyHost, value); }
    public string ProxyPortText { get => _proxyPortText; set => SetProperty(ref _proxyPortText, value); }
    public string ProxyUsername { get => _proxyUsername; set => SetProperty(ref _proxyUsername, value); }
    public string ProxyPassword { get => _proxyPassword; set => SetProperty(ref _proxyPassword, value); }
    public string DefaultUserAgent { get => _defaultUserAgent; set => SetProperty(ref _defaultUserAgent, value); }

    public SiteLogin? SelectedSiteLogin
    {
        get => _selectedSiteLogin;
        set
        {
            if (SetProperty(ref _selectedSiteLogin, value))
            {
                if (value is not null)
                {
                    LoginHostPattern = value.HostPattern;
                    LoginUsername = value.Username;
                    LoginAuthType = value.AuthType;
                    LoginPassword = string.Empty; // Keep masked unless explicitly replaced
                }
                OnPropertyChanged(nameof(HasSelectedSiteLogin));
            }
        }
    }

    public bool HasSelectedSiteLogin => _selectedSiteLogin is not null;
    public string LoginHostPattern { get => _loginHostPattern; set => SetProperty(ref _loginHostPattern, value); }
    public string LoginUsername { get => _loginUsername; set => SetProperty(ref _loginUsername, value); }
    public string LoginPassword { get => _loginPassword; set => SetProperty(ref _loginPassword, value); }
    public SiteAuthType LoginAuthType { get => _loginAuthType; set => SetProperty(ref _loginAuthType, value); }

    public bool AntivirusEnabled { get => _antivirusEnabled; set => SetProperty(ref _antivirusEnabled, value); }
    public string AntivirusExecutablePath { get => _antivirusExecutablePath; set => SetProperty(ref _antivirusExecutablePath, value); }
    public string AntivirusArgumentsTemplate { get => _antivirusArgumentsTemplate; set => SetProperty(ref _antivirusArgumentsTemplate, value); }

    public string AdditionalChromiumExtensionIds
    {
        get => _additionalChromiumExtensionIds;
        set => SetProperty(ref _additionalChromiumExtensionIds, value);
    }

    public string BrowserIntegrationMessage
    {
        get => _browserIntegrationMessage;
        private set => SetProperty(ref _browserIntegrationMessage, value);
    }

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    public async Task LoadAsync()
    {
        DefaultDownloadRoot = await _settings.GetAsync(SettingKeys.DefaultDownloadRoot)
            ?? ForrestDatabase.GetDefaultDownloadsFolder();
        LaunchAtStartup = IsStartupRegistryEnabled() || await _settings.GetBoolAsync(SettingKeys.LaunchAtStartup, false);
        MinimizeToTrayOnClose = await _settings.GetBoolAsync(SettingKeys.MinimizeToTrayOnClose, false);
        ShowDropTargetOnStartup = await _settings.GetBoolAsync(SettingKeys.ShowDropTargetOnStartup, false);
        AutoMonitorClipboard = await _settings.GetBoolAsync(SettingKeys.AutoMonitorClipboard, false);

        DefaultMaxConnections = await _settings.GetIntAsync(SettingKeys.DefaultMaxConnections, 8);
        MaxConcurrentDownloads = await _settings.GetIntAsync(SettingKeys.MaxConcurrentDownloads, 4);
        long globalBps = await _settings.GetLongAsync(SettingKeys.GlobalSpeedLimitBytesPerSec, 0);
        GlobalSpeedLimitKbps = globalBps > 0 ? globalBps / 1024L : 0;
        DefaultRetryAttempts = await _settings.GetIntAsync(SettingKeys.DefaultRetryAttempts, 10);
        RetryBaseDelaySeconds = await _settings.GetIntAsync(SettingKeys.RetryBaseDelaySeconds, 2);
        AutoVerifySha256 = await _settings.GetBoolAsync(SettingKeys.AutoVerifySha256, true);

        string? proxyTypeRaw = await _settings.GetAsync(SettingKeys.ProxyTypeSetting);
        ProxyType = Enum.TryParse<ProxyType>(proxyTypeRaw, out ProxyType pt) ? pt : ProxyType.System;
        ProxyHost = await _settings.GetAsync(SettingKeys.ProxyHost) ?? string.Empty;
        ProxyPortText = await _settings.GetAsync(SettingKeys.ProxyPort) ?? string.Empty;
        ProxyUsername = await _settings.GetAsync(SettingKeys.ProxyUsername) ?? string.Empty;
        string? encProxyPw = await _settings.GetAsync(SettingKeys.ProxyEncryptedPassword);
        if (!string.IsNullOrWhiteSpace(encProxyPw))
        {
            try { ProxyPassword = _secretProtector.Unprotect(encProxyPw); } catch { ProxyPassword = string.Empty; }
        }
        DefaultUserAgent = await _settings.GetAsync(SettingKeys.DefaultUserAgent) ?? string.Empty;

        AntivirusEnabled = await _settings.GetBoolAsync(SettingKeys.AntivirusEnabled, false);
        AntivirusExecutablePath = await _settings.GetAsync(SettingKeys.AntivirusExecutablePath)
            ?? @"C:\Program Files\Windows Defender\MpCmdRun.exe";
        AntivirusArgumentsTemplate = await _settings.GetAsync(SettingKeys.AntivirusArgumentsTemplate)
            ?? "-Scan -ScanType 3 -File \"{file}\"";
        AdditionalChromiumExtensionIds = await _settings.GetAsync(SettingKeys.AdditionalChromiumExtensionIds) ?? string.Empty;

        await ReloadCategoriesAsync();
        await ReloadSiteLoginsAsync();
        ReloadBrowserHostStatuses();
    }

    [RelayCommand]
    private async Task SaveAllSettingsAsync()
    {
        await _settings.SetAsync(SettingKeys.DefaultDownloadRoot, DefaultDownloadRoot.Trim());
        await _settings.SetAsync(SettingKeys.LaunchAtStartup, LaunchAtStartup ? "true" : "false");
        await _settings.SetAsync(SettingKeys.MinimizeToTrayOnClose, MinimizeToTrayOnClose ? "true" : "false");
        await _settings.SetAsync(SettingKeys.ShowDropTargetOnStartup, ShowDropTargetOnStartup ? "true" : "false");
        await _settings.SetAsync(SettingKeys.AutoMonitorClipboard, AutoMonitorClipboard ? "true" : "false");

        await _settings.SetAsync(SettingKeys.DefaultMaxConnections, DefaultMaxConnections.ToString(CultureInfo.InvariantCulture));
        await _settings.SetAsync(SettingKeys.MaxConcurrentDownloads, MaxConcurrentDownloads.ToString(CultureInfo.InvariantCulture));
        long kbps = double.IsNaN(GlobalSpeedLimitKbps) || GlobalSpeedLimitKbps <= 0 ? 0L : (long)Math.Round(GlobalSpeedLimitKbps);
        await _downloadManager.SetGlobalSpeedLimitAsync(kbps * 1024L);
        await _settings.SetAsync(SettingKeys.DefaultRetryAttempts, DefaultRetryAttempts.ToString(CultureInfo.InvariantCulture));
        await _settings.SetAsync(SettingKeys.RetryBaseDelaySeconds, RetryBaseDelaySeconds.ToString(CultureInfo.InvariantCulture));
        await _settings.SetAsync(SettingKeys.AutoVerifySha256, AutoVerifySha256 ? "true" : "false");

        await _settings.SetAsync(SettingKeys.ProxyTypeSetting, ProxyType.ToString());
        await _settings.SetAsync(SettingKeys.ProxyHost, ProxyHost.Trim());
        await _settings.SetAsync(SettingKeys.ProxyPort, ProxyPortText.Trim());
        await _settings.SetAsync(SettingKeys.ProxyUsername, ProxyUsername.Trim());
        if (!string.IsNullOrEmpty(ProxyPassword))
        {
            await _settings.SetAsync(SettingKeys.ProxyEncryptedPassword, _secretProtector.Protect(ProxyPassword));
        }
        else
        {
            await _settings.DeleteAsync(SettingKeys.ProxyEncryptedPassword);
        }
        await _settings.SetAsync(SettingKeys.DefaultUserAgent, DefaultUserAgent.Trim());

        await _settings.SetAsync(SettingKeys.AntivirusEnabled, AntivirusEnabled ? "true" : "false");
        await _settings.SetAsync(SettingKeys.AntivirusExecutablePath, AntivirusExecutablePath.Trim());
        await _settings.SetAsync(SettingKeys.AntivirusArgumentsTemplate, AntivirusArgumentsTemplate.Trim());
        await _settings.SetAsync(SettingKeys.AdditionalChromiumExtensionIds, AdditionalChromiumExtensionIds.Trim());

        ApplyStartupRegistry(LaunchAtStartup);

        StatusMessage = "Settings saved and applied.";
        SettingsApplied?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task AddCategoryAsync()
    {
        if (string.IsNullOrWhiteSpace(CategoryName)) return;

        int nextSort = Categories.Select(c => c.SortOrder).DefaultIfEmpty(0).Max() + 1;
        Category created = await _categoriesRepo.AddAsync(new Category
        {
            Name = CategoryName.Trim(),
            Extensions = CategoryExtensions.Trim(),
            SaveFolder = string.IsNullOrWhiteSpace(CategorySaveFolder) ? DefaultDownloadRoot : CategorySaveFolder.Trim(),
            IsDefault = false,
            SortOrder = nextSort
        });

        await ReloadCategoriesAsync();
        SelectedCategory = Categories.FirstOrDefault(c => c.Id == created.Id);
        StatusMessage = $"Added category '{created.Name}'.";
        SettingsApplied?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task SaveCategoryAsync()
    {
        if (_selectedCategory is null || string.IsNullOrWhiteSpace(CategoryName)) return;

        _selectedCategory.Name = CategoryName.Trim();
        _selectedCategory.Extensions = CategoryExtensions.Trim();
        _selectedCategory.SaveFolder = CategorySaveFolder.Trim();
        await _categoriesRepo.UpdateAsync(_selectedCategory);
        await ReloadCategoriesAsync();
        StatusMessage = $"Updated category '{CategoryName}'.";
        SettingsApplied?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task DeleteCategoryAsync()
    {
        if (_selectedCategory is null || !CanDeleteSelectedCategory) return;

        string name = _selectedCategory.Name;
        await _categoriesRepo.DeleteAsync(_selectedCategory.Id);
        await ReloadCategoriesAsync();
        StatusMessage = $"Deleted category '{name}'.";
        SettingsApplied?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task AddSiteLoginAsync()
    {
        if (string.IsNullOrWhiteSpace(LoginHostPattern) || string.IsNullOrWhiteSpace(LoginUsername)) return;

        var login = new SiteLogin
        {
            HostPattern = LoginHostPattern.Trim(),
            Username = LoginUsername.Trim(),
            EncryptedPassword = _secretProtector.Protect(LoginPassword ?? string.Empty),
            AuthType = LoginAuthType
        };

        await _siteLoginsRepo.AddAsync(login);
        LoginPassword = string.Empty;
        await ReloadSiteLoginsAsync();
        SelectedSiteLogin = SiteLogins.FirstOrDefault(s => s.Id == login.Id);
        StatusMessage = $"Saved credentials for '{login.HostPattern}'.";
    }

    [RelayCommand]
    private async Task UpdateSiteLoginAsync()
    {
        if (_selectedSiteLogin is null || string.IsNullOrWhiteSpace(LoginHostPattern)) return;

        _selectedSiteLogin.HostPattern = LoginHostPattern.Trim();
        _selectedSiteLogin.Username = LoginUsername.Trim();
        _selectedSiteLogin.AuthType = LoginAuthType;
        if (!string.IsNullOrEmpty(LoginPassword))
        {
            _selectedSiteLogin.EncryptedPassword = _secretProtector.Protect(LoginPassword);
        }

        await _siteLoginsRepo.UpdateAsync(_selectedSiteLogin);
        LoginPassword = string.Empty;
        await ReloadSiteLoginsAsync();
        StatusMessage = $"Updated credentials for '{LoginHostPattern}'.";
    }

    [RelayCommand]
    private async Task DeleteSiteLoginAsync()
    {
        if (_selectedSiteLogin is null) return;
        string pattern = _selectedSiteLogin.HostPattern;
        await _siteLoginsRepo.DeleteAsync(_selectedSiteLogin.Id);
        await ReloadSiteLoginsAsync();
        StatusMessage = $"Removed credentials for '{pattern}'.";
    }

    private async Task ReloadCategoriesAsync()
    {
        long? prevId = _selectedCategory?.Id;
        IReadOnlyList<Category> cats = await _categoriesRepo.GetAllAsync();
        Categories.Clear();
        foreach (Category c in cats) Categories.Add(c);
        SelectedCategory = prevId.HasValue
            ? Categories.FirstOrDefault(c => c.Id == prevId.Value) ?? Categories.FirstOrDefault()
            : Categories.FirstOrDefault();
    }

    private async Task ReloadSiteLoginsAsync()
    {
        Guid? prevId = _selectedSiteLogin?.Id;
        IReadOnlyList<SiteLogin> logins = await _siteLoginsRepo.GetAllAsync();
        SiteLogins.Clear();
        foreach (SiteLogin l in logins) SiteLogins.Add(l);
        SelectedSiteLogin = prevId.HasValue
            ? SiteLogins.FirstOrDefault(l => l.Id == prevId.Value) ?? SiteLogins.FirstOrDefault()
            : SiteLogins.FirstOrDefault();
    }

    private static bool IsStartupRegistryEnabled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegistryKey, writable: false);
            return key?.GetValue(StartupValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyStartupRegistry(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegistryKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(StartupRegistryKey, writable: true);
            if (key is null) return;

            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(StartupValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(StartupValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry permission restrictions
        }
    }

    [RelayCommand]
    private async Task RegisterBrowserHostAsync()
    {
        string? exePath = ResolveNativeHostExecutablePath();
        if (exePath is null)
        {
            BrowserIntegrationMessage = "Could not locate Forrest.NativeHost.exe. Build the solution first.";
            return;
        }

        try
        {
            var ids = new List<string> { BrowserHostRegistrationService.DefaultChromiumExtensionId };
            foreach (string raw in AdditionalChromiumExtensionIds.Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!ids.Contains(raw, StringComparer.OrdinalIgnoreCase))
                {
                    ids.Add(raw);
                }
            }

            await _settings.SetAsync(SettingKeys.AdditionalChromiumExtensionIds, AdditionalChromiumExtensionIds.Trim());
            _browserRegistration.Register(exePath, ids);
            ReloadBrowserHostStatuses();
            BrowserIntegrationMessage = $"Registered Native Messaging host for Chrome, Edge, Brave, and Firefox ({exePath}).";
        }
        catch (Exception ex)
        {
            BrowserIntegrationMessage = $"Failed to register browser host: {ex.Message}";
        }
    }

    [RelayCommand]
    private void UnregisterBrowserHost()
    {
        try
        {
            _browserRegistration.Unregister();
            ReloadBrowserHostStatuses();
            BrowserIntegrationMessage = "Unregistered Forrest Native Messaging host from all browsers.";
        }
        catch (Exception ex)
        {
            BrowserIntegrationMessage = $"Failed to unregister browser host: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenExtensionFolder()
    {
        string? extFolder = ResolveExtensionFolderPath();
        if (extFolder is null)
        {
            BrowserIntegrationMessage = "Could not locate the Forrest.Extension folder.";
            return;
        }

        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{extFolder}\"") { UseShellExecute = true });
        BrowserIntegrationMessage = $"Opened extension folder: {extFolder}";
    }

    [RelayCommand]
    private void CopyExtensionId()
    {
        var pkg = new DataPackage();
        pkg.SetText(DefaultExtensionId);
        Clipboard.SetContent(pkg);
        BrowserIntegrationMessage = $"Copied Extension ID '{DefaultExtensionId}' to clipboard.";
    }

    private void ReloadBrowserHostStatuses()
    {
        BrowserHostStatuses.Clear();
        foreach (BrowserHostStatus status in _browserRegistration.GetStatus())
        {
            BrowserHostStatuses.Add(new BrowserRegistrationStatusItem
            {
                BrowserName = status.BrowserName,
                IsRegistered = status.IsRegistryRegistered && status.ManifestExists && status.ManifestValid
            });
        }
    }

    private static string? ResolveNativeHostExecutablePath()
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory)) roots.Add(AppContext.BaseDirectory);
        string? procDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(procDir) && !roots.Contains(procDir, StringComparer.OrdinalIgnoreCase))
        {
            roots.Add(procDir);
        }

        foreach (string root in roots)
        {
            string adjacent = Path.Combine(root, "Forrest.NativeHost.exe");
            if (File.Exists(adjacent)) return adjacent;

            DirectoryInfo? dir = new DirectoryInfo(root);
            for (int depth = 0; depth < 7 && dir is not null; depth++)
            {
                string[] candidates =
                [
                    Path.Combine("Forrest.NativeHost", "bin", "x64", "Release", "net10.0", "Forrest.NativeHost.exe"),
                    Path.Combine("src", "Forrest.NativeHost", "bin", "x64", "Release", "net10.0", "Forrest.NativeHost.exe"),
                    Path.Combine("Forrest.NativeHost", "bin", "Release", "net10.0", "Forrest.NativeHost.exe"),
                    Path.Combine("src", "Forrest.NativeHost", "bin", "Release", "net10.0", "Forrest.NativeHost.exe"),
                    Path.Combine("Forrest.NativeHost", "bin", "x64", "Debug", "net10.0", "Forrest.NativeHost.exe"),
                    Path.Combine("src", "Forrest.NativeHost", "bin", "x64", "Debug", "net10.0", "Forrest.NativeHost.exe")
                ];

                foreach (string rel in candidates)
                {
                    string candidate = Path.GetFullPath(Path.Combine(dir.FullName, rel));
                    if (File.Exists(candidate)) return candidate;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    private static string? ResolveExtensionFolderPath()
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory)) roots.Add(AppContext.BaseDirectory);
        string? procDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(procDir) && !roots.Contains(procDir, StringComparer.OrdinalIgnoreCase))
        {
            roots.Add(procDir);
        }

        foreach (string root in roots)
        {
            foreach (string rel in new[] { "Extension", "Forrest.Extension" })
            {
                string adjacent = Path.Combine(root, rel);
                if (File.Exists(Path.Combine(adjacent, "manifest.json"))) return adjacent;
            }

            DirectoryInfo? dir = new DirectoryInfo(root);
            for (int depth = 0; depth < 7 && dir is not null; depth++)
            {
                foreach (string rel in new[] { Path.Combine("src", "Forrest.Extension"), "Forrest.Extension", "Extension" })
                {
                    string candidate = Path.GetFullPath(Path.Combine(dir.FullName, rel));
                    if (File.Exists(Path.Combine(candidate, "manifest.json"))) return candidate;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }
}
